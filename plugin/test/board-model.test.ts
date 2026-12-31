import assert from "node:assert/strict"
import test from "node:test"
import {
    attachmentRows as sharedAttachmentRows,
    attachmentSize as sharedAttachmentSize,
    deliveryView as sharedDeliveryView,
    detailMeta as sharedDetailMeta,
    detailMetaGroups as sharedDetailMetaGroups,
} from "../src/ui-model.ts"
import {
    availableTaskActions as sharedAvailableTaskActions,
    TASK_ACTION_LABELS as SHARED_TASK_ACTION_LABELS,
} from "../src/ui-actions.ts"
import { projectGlossary } from "../src/glossary-view.ts"
import { laneTasksFor } from "../src/tui-controller.ts"
import { loopRestartToast as sharedLoopRestartToast, type LoopRestartReply } from "../src/loop-restart.ts"
import {
    displayWidth as sharedDisplayWidth,
    effectiveTags as sharedEffectiveTags,
    parseTagInput as sharedParseTagInput,
    riskRole as sharedRiskRole,
    tagsMatch as sharedTagsMatch,
    taskTags as sharedTaskTags,
    truncate as sharedTruncate,
    withLaneTags as sharedWithLaneTags,
} from "../src/tui-format.ts"
import { tagChipLine as sharedTagChipLine, tagFilterLabel as sharedTagFilterLabel } from "../src/tui-view.ts"
import {
    applyColumnSort as sharedApply,
    COLUMN_SORT_CHOICES as SHARED_COLUMN_SORT_CHOICES,
    columnSort as sharedColumnSort,
    defaultDirection as sharedDefaultDirection,
    defaultSortState as sharedDefaultSortState,
    directionGlyph as sharedDirectionGlyph,
    directionHint as sharedDirectionHint,
    flipColumnSort as sharedFlip,
    otherDirection as sharedOtherDirection,
    sortChoiceOptions as sharedSortChoiceOptions,
    sortDialogTitle as sharedSortDialogTitle,
    sortDirectionOptions as sharedSortDirectionOptions,
    SORT_CHOICES as SHARED_SORT_CHOICES,
    sortKeyLabel as sharedSortKeyLabel,
    sortKeyShort as sharedSortKeyShort,
    sortLinkLabel as sharedSortLinkLabel,
    sortTasks as sharedSortTasks,
    toggleSortSync as sharedToggleSortSync,
    toggledColumnSorts as sharedToggledColumnSorts,
    TOPOLOGICAL_CYCLE_WARNING as SHARED_TOPOLOGICAL_CYCLE_WARNING,
    topologicalOrder as sharedTopologicalOrder,
    topologicalSortWarning as sharedTopologicalSortWarning,
    withColumnSort as sharedWithColumnSort,
} from "../src/ui-model.ts"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BoardModelModule,
    type BoardGlossaryTerm,
    type BoardSort,
    type BoardSortState,
    type BoardState,
    type BoardStatus,
    type BoardTask,
    type TagFilters,
} from "./support/psychoscript.ts"

// State-based unit tests for the pure board read model and sort projection.
// Fixed inputs are passed directly to pure functions and only returned values
// are asserted. Parity cases keep the GUI projection aligned with the shared
// ui-model.ts sorting semantics used by the TUI.

const model = loadPsychoscript<
    BoardModelModule & {
        visibleText(value: unknown): string
        riskTone(risk: string | undefined): string
        deliveryBar(delivery: BoardTask["delivery"], width?: number): string
        deliverySummary(delivery: BoardTask["delivery"]): string
        deliveryView(delivery: BoardTask["delivery"]): Record<string, unknown> | undefined
        detailMetaGroups(
            task: BoardTask,
            currentId?: string,
        ): Array<{
            id: string
            title: string
            rows: Array<{ id: string; label: string; value: string; linkId: string }>
        }>
        detailMetaModel(
            task: BoardTask,
            currentId?: string,
        ): Array<{
            id: string
            title: string
            rows: Array<{ id: string; label: string; value: string; linkId: string; index: number }>
        }>
        directionHint(direction: string): string
        riskRole(risk: string | undefined): string
        sortDialogTitle(column: string): string
        sortLinkLabel(sync: boolean): string
        TOPOLOGICAL_CYCLE_WARNING: string
        topologicalOrder(tasks: BoardTask[]): { ids: string[]; hasCycle: boolean }
    }
>(psychoscriptPath("board-model.js"))

type TableCase<Input, Output> = { name: string; input: Input; expected: Output }

function unitCases<Input, Output>(
    group: string,
    act: (input: Input) => Output,
    cases: readonly TableCase<Input, Output>[],
): void {
    for (const entry of cases) {
        test(`${group}: ${entry.name}`, () => {
            // Arrange
            const input = entry.input

            // Act
            const actual = act(input)

            // Assert
            assert.deepEqual(actual, entry.expected)
        })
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

function defaultSortFixture(): BoardSortState {
    const columns: Record<string, BoardSort> = {}
    for (const column of ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"]) {
        columns[column] = { key: "updated", direction: "desc" }
    }
    return { sync: true, active: { key: "updated", direction: "desc" }, columns }
}

function baseState(overrides: Partial<BoardState> = {}): BoardState {
    return {
        version: 1,
        phase: "idle",
        directory: "",
        initialized: false,
        tasks: [],
        status: null,
        loop: null,
        loaded: false,
        refreshing: false,
        restarting: false,
        fleetMissing: false,
        filter: "",
        sort: defaultSortFixture(),
        detail: { id: "", task: null, history: [], loading: false, error: "" },
        rules: { open: false, rules: [], loading: false, error: "" },
        glossary: { open: false, terms: [], loading: false, error: "" },
        viewMode: "side",
        sessionId: "",
        placement: "side",
        error: "",
        notice: "",
        ...overrides,
    }
}

function readyState(overrides: Partial<BoardState> = {}): BoardState {
    return baseState({
        version: 2,
        phase: "ready",
        directory: "/repo",
        initialized: true,
        loaded: true,
        ...overrides,
    })
}

function sortedIds(tasks: BoardTask[], sort?: BoardSort): string[] {
    return model.sortTasks(tasks, sort).map((entry) => entry.id)
}

type LayoutGeometry = { visibleColumns: number; columnWidth: number | string; gap: number; width: number }
type ColumnModel = ReturnType<BoardModelModule["boardModel"]>["columns"][number]
type ExtendedColumn = ColumnModel & { error?: boolean; emptyText?: string }
type ExtendedBoardModel = Omit<ReturnType<BoardModelModule["boardModel"]>, "columns"> & {
    columns: ExtendedColumn[]
    scrollCue?: boolean
    loading?: boolean
    filterQuery?: string
    filterCountText?: string
    filterSummary?: string
    sortWarning?: string
    matchCount?: number | null
    viewForced?: boolean
    region?: string
}
type LayoutModel = ExtendedBoardModel & { layout: LayoutGeometry }
type WidthState = BoardState & { width?: number }

function widthState(overrides: Partial<WidthState> = {}): WidthState {
    return { ...readyState(), ...overrides }
}

function boardLayoutModel(state: WidthState, signalVersion = 3): LayoutModel {
    return model.boardModel(state, signalVersion) as LayoutModel
}

function project(state: BoardState | WidthState, signalVersion: number): ExtendedBoardModel {
    return model.boardModel(state, signalVersion)
}

function projectSortState(state: BoardSortState): {
    sync: boolean
    active?: BoardSort
    columns: Record<string, BoardSort | undefined>
} {
    return {
        sync: state.sync,
        active: state.active,
        columns: {
            ready: state.columns.ready,
            doing: state.columns.doing,
            done: state.columns.done,
        },
    }
}

const unsortedTasks = [
    task("T-0004", { title: "Bravo", priority: 2, size: "S", updated_at: undefined }),
    task("T-0002", { title: "alpha", priority: Number.NaN, size: "XL", updated_at: "2026-01-02T00:00:00Z" }),
    task("T-0001", { title: "alpha", priority: 1, size: "L", updated_at: "2026-01-02T00:00:00Z" }),
    task("T-0003", { title: "Bravo", priority: 2, size: "XS", updated_at: "2026-01-01T00:00:00Z" }),
]

unitCases("sortKeyLabel", (choice: string) => model.sortKeyLabel(choice), [
    { name: "priority", input: "priority", expected: "Priority" },
    { name: "created", input: "created", expected: "Created" },
    { name: "updated", input: "updated", expected: "Last changed" },
    { name: "completed", input: "completed", expected: "Completed" },
    { name: "started", input: "started", expected: "Started" },
    { name: "title", input: "title", expected: "Title" },
    { name: "size", input: "size", expected: "Size" },
    { name: "topological", input: "topological", expected: "Topological sort" },
    { name: "default", input: "default", expected: "Default order" },
    { name: "unknown", input: "unknown", expected: "Default order" },
])

unitCases("sortDialogTitle", (column: string) => model.sortDialogTitle(column), [
    { name: "backlog", input: "backlog", expected: "Sort Backlog" },
    { name: "ready", input: "ready", expected: "Sort Ready" },
    { name: "doing", input: "doing", expected: "Sort In progress" },
    { name: "archived", input: "archived", expected: "Sort Archived" },
    { name: "unknown title-cases", input: "customlane", expected: "Sort Customlane" },
])

test("BOARD_COLUMNS labels the doing lane In progress while keeping its wire id", () => {
    // Arrange
    const columns = model.BOARD_COLUMNS

    // Act
    const doing = columns.find((column) => column.id === "doing")

    // Assert
    assert.equal(doing?.title, "In progress")
})

unitCases("sortLinkLabel", (sync: boolean) => model.sortLinkLabel(sync), [
    { name: "linked sorts", input: true, expected: "Link sorts: on" },
    { name: "independent sorts", input: false, expected: "Link sorts: off" },
])

unitCases("sortKeyShort", (choice: string) => model.sortKeyShort(choice), [
    { name: "priority", input: "priority", expected: "P" },
    { name: "updated", input: "updated", expected: "Changed" },
    { name: "topological", input: "topological", expected: "Topo" },
    { name: "default", input: "default", expected: "Sort" },
    { name: "unknown", input: "unknown", expected: "Sort" },
])

unitCases("defaultDirection", (key: string) => model.defaultDirection(key), [
    { name: "created descends", input: "created", expected: "desc" },
    { name: "updated descends", input: "updated", expected: "desc" },
    { name: "completed descends", input: "completed", expected: "desc" },
    { name: "started descends", input: "started", expected: "desc" },
    { name: "priority descends", input: "priority", expected: "desc" },
    { name: "title ascends", input: "title", expected: "asc" },
    { name: "size ascends", input: "size", expected: "asc" },
    { name: "topological ascends", input: "topological", expected: "asc" },
    { name: "unknown ascends", input: "unknown", expected: "asc" },
])

unitCases("otherDirection", (direction: string) => model.otherDirection(direction), [
    { name: "asc becomes desc", input: "asc", expected: "desc" },
    { name: "desc becomes asc", input: "desc", expected: "asc" },
])

unitCases("directionGlyph", (direction: string) => model.directionGlyph(direction), [
    { name: "asc", input: "asc", expected: "↑" },
    { name: "desc", input: "desc", expected: "↓" },
])

unitCases("directionHint", (direction: string) => model.directionHint(direction), [
    { name: "asc", input: "asc", expected: "Asc ↑" },
    { name: "desc", input: "desc", expected: "Desc ↓" },
])

unitCases(
    "columnSort",
    (input: { sorts?: Record<string, BoardSort>; column: string }) => model.columnSort(input.sorts, input.column),
    [
        {
            name: "reads a configured column",
            input: { sorts: { ready: { key: "priority", direction: "asc" as const } }, column: "ready" },
            expected: { key: "priority", direction: "asc" },
        },
        {
            name: "returns undefined for a missing column",
            input: { sorts: { ready: { key: "priority", direction: "asc" as const } }, column: "doing" },
            expected: undefined,
        },
        {
            name: "returns undefined without a sort map",
            input: { sorts: undefined, column: "ready" },
            expected: undefined,
        },
    ],
)

unitCases("sortTasks", (input: { tasks: BoardTask[]; sort?: BoardSort }) => sortedIds(input.tasks, input.sort), [
    {
        name: "orders by priority with missing values last",
        input: { tasks: unsortedTasks, sort: { key: "priority", direction: "asc" } },
        expected: ["T-0001", "T-0003", "T-0004", "T-0002"],
    },
    {
        name: "orders by title case-insensitively",
        input: { tasks: unsortedTasks, sort: { key: "title", direction: "asc" } },
        expected: ["T-0001", "T-0002", "T-0003", "T-0004"],
    },
    {
        name: "orders by size rank descending",
        input: { tasks: unsortedTasks, sort: { key: "size", direction: "desc" } },
        expected: ["T-0001", "T-0004", "T-0003", "T-0002"],
    },
    {
        name: "orders by updated time descending with missing values last",
        input: { tasks: unsortedTasks, sort: { key: "updated", direction: "desc" } },
        expected: ["T-0001", "T-0002", "T-0003", "T-0004"],
    },
    {
        name: "keeps input order without a sort",
        input: { tasks: unsortedTasks, sort: undefined },
        expected: ["T-0004", "T-0002", "T-0001", "T-0003"],
    },
    {
        name: "treats absent created timestamps as missing",
        input: {
            tasks: [task("T-0002", { created_at: undefined }), task("T-0001", { created_at: "2026-01-01T00:00:00Z" })],
            sort: { key: "created", direction: "asc" },
        },
        expected: ["T-0001", "T-0002"],
    },
    {
        name: "falls back to id order for an unknown sort key",
        input: { tasks: [task("T-0002"), task("T-0001")], sort: { key: "unknown", direction: "asc" } },
        expected: ["T-0001", "T-0002"],
    },
    {
        name: "breaks ties by id when both values are missing",
        input: {
            tasks: [task("T-0002", { updated_at: undefined }), task("T-0001", { updated_at: undefined })],
            sort: { key: "updated", direction: "desc" },
        },
        expected: ["T-0001", "T-0002"],
    },
])

test("sortTasks returns a new array without mutating the input", () => {
    // Arrange
    const tasks = [task("T-0002"), task("T-0001")]
    const original = [...tasks]

    // Act
    const sorted = model.sortTasks(tasks)

    // Assert
    assert.notEqual(sorted, tasks)
    assert.deepEqual(tasks, original)
})

unitCases(
    "compareTasks",
    (input: { left: BoardTask; right: BoardTask; sort: BoardSort }) =>
        model.compareTasks(input.left, input.right, input.sort),
    [
        {
            name: "returns zero for the same task",
            input: {
                left: task("T-0001"),
                right: task("T-0001"),
                sort: { key: "priority", direction: "asc" },
            },
            expected: 0,
        },
        {
            name: "breaks ties by id ascending",
            input: {
                left: task("T-0001"),
                right: task("T-0002"),
                sort: { key: "priority", direction: "asc" },
            },
            expected: -1,
        },
        {
            name: "breaks ties by id descending",
            input: {
                left: task("T-0002"),
                right: task("T-0001"),
                sort: { key: "priority", direction: "asc" },
            },
            expected: 1,
        },
    ],
)

test("withColumnSort removes a column sort without mutating the input map", () => {
    // Arrange
    const original: Record<string, BoardSort> = { ready: { key: "priority", direction: "asc" } }

    // Act
    const removed = model.withColumnSort(original, "ready")

    // Assert
    assert.deepEqual(removed, {})
    assert.deepEqual(original, { ready: { key: "priority", direction: "asc" } })
})

test("withColumnSort adds a column sort without mutating the input map", () => {
    // Arrange
    const original: Record<string, BoardSort> = { ready: { key: "priority", direction: "asc" } }

    // Act
    const added = model.withColumnSort(original, "doing", { key: "size", direction: "desc" })

    // Assert
    assert.deepEqual(added, {
        ready: { key: "priority", direction: "asc" },
        doing: { key: "size", direction: "desc" },
    })
    assert.deepEqual(original, { ready: { key: "priority", direction: "asc" } })
})

test("toggledColumnSorts flips the direction of an existing column", () => {
    // Arrange
    const original: Record<string, BoardSort> = { ready: { key: "priority", direction: "asc" } }

    // Act
    const flipped = model.toggledColumnSorts(original, "ready")

    // Assert
    assert.deepEqual(flipped, { ready: { key: "priority", direction: "desc" } })
    assert.deepEqual(original, { ready: { key: "priority", direction: "asc" } })
})

test("toggledColumnSorts returns the same map when the column is absent", () => {
    // Arrange
    const original: Record<string, BoardSort> = { ready: { key: "priority", direction: "asc" } }

    // Act
    const untouched = model.toggledColumnSorts(original, "doing")

    // Assert
    assert.equal(untouched, original)
})

unitCases(
    "applyColumnSort",
    (input: { state: BoardSortState; choice: string; direction?: string }) =>
        projectSortState(model.applyColumnSort(input.state, "ready", input.choice, input.direction)),
    [
        {
            name: "sync default clears active and column sorts",
            input: { state: defaultSortFixture(), choice: "default" },
            expected: {
                sync: true,
                active: undefined,
                columns: { ready: undefined, doing: undefined, done: undefined },
            },
        },
        {
            name: "sync keyed choice applies to all columns",
            input: { state: defaultSortFixture(), choice: "priority" },
            expected: {
                sync: true,
                active: { key: "priority", direction: "desc" },
                columns: {
                    ready: { key: "priority", direction: "desc" },
                    doing: { key: "priority", direction: "desc" },
                    done: { key: "priority", direction: "desc" },
                },
            },
        },
        {
            name: "sync explicit direction overrides the default",
            input: { state: defaultSortFixture(), choice: "created", direction: "asc" },
            expected: {
                sync: true,
                active: { key: "created", direction: "asc" },
                columns: {
                    ready: { key: "created", direction: "asc" },
                    doing: { key: "created", direction: "asc" },
                    done: { key: "created", direction: "asc" },
                },
            },
        },
        {
            name: "unsynced default clears only the selected column",
            input: { state: { ...defaultSortFixture(), sync: false }, choice: "default" },
            expected: {
                sync: false,
                active: undefined,
                columns: {
                    ready: undefined,
                    doing: { key: "updated", direction: "desc" },
                    done: { key: "updated", direction: "desc" },
                },
            },
        },
        {
            name: "unsynced keyed choice updates only the selected column",
            input: { state: { ...defaultSortFixture(), sync: false }, choice: "size" },
            expected: {
                sync: false,
                active: { key: "size", direction: "asc" },
                columns: {
                    ready: { key: "size", direction: "asc" },
                    doing: { key: "updated", direction: "desc" },
                    done: { key: "updated", direction: "desc" },
                },
            },
        },
    ],
)

test("flipColumnSort ignores a column without an active sort", () => {
    // Arrange
    const defaulted: BoardSortState = { sync: true, active: undefined, columns: {} }

    // Act
    const actual = model.flipColumnSort(defaulted, "ready")

    // Assert
    assert.equal(actual, defaulted)
})

unitCases(
    "flipColumnSort",
    (input: { state: BoardSortState }) => projectSortState(model.flipColumnSort(input.state, "ready")),
    [
        {
            name: "flips every column when sync is on",
            input: { state: defaultSortFixture() },
            expected: {
                sync: true,
                active: { key: "updated", direction: "asc" },
                columns: {
                    ready: { key: "updated", direction: "asc" },
                    doing: { key: "updated", direction: "asc" },
                    done: { key: "updated", direction: "asc" },
                },
            },
        },
        {
            name: "flips only the selected column when sync is off",
            input: { state: { ...defaultSortFixture(), sync: false } },
            expected: {
                sync: false,
                active: { key: "updated", direction: "asc" },
                columns: {
                    ready: { key: "updated", direction: "asc" },
                    doing: { key: "updated", direction: "desc" },
                    done: { key: "updated", direction: "desc" },
                },
            },
        },
    ],
)

unitCases(
    "toggleSortSync",
    (input: { state: BoardSortState }) => {
        const next = model.toggleSortSync(input.state)
        return { sync: next.sync, active: next.active, columns: next.columns }
    },
    [
        {
            name: "turns sync off while preserving column sorts",
            input: { state: defaultSortFixture() },
            expected: {
                sync: false,
                active: { key: "updated", direction: "desc" },
                columns: defaultSortFixture().columns,
            },
        },
        {
            name: "clears columns when turning sync on without an active sort",
            input: {
                state: {
                    sync: false,
                    active: undefined,
                    columns: { ready: { key: "priority", direction: "asc" } },
                },
            },
            expected: { sync: true, active: undefined, columns: {} },
        },
        {
            name: "reapplies the active sort when turning sync on",
            input: { state: { ...defaultSortFixture(), sync: false } },
            expected: {
                sync: true,
                active: { key: "updated", direction: "desc" },
                columns: defaultSortFixture().columns,
            },
        },
    ],
)

unitCases("sortChoiceOptions", (column: string | undefined) => model.sortChoiceOptions(column).map((item) => item.id), [
    {
        name: "returns all choices without a column",
        input: undefined,
        expected: SHARED_SORT_CHOICES.map((item) => item.id),
    },
    {
        name: "filters choices for a known column",
        input: "ready",
        expected: [...SHARED_COLUMN_SORT_CHOICES.ready],
    },
    {
        name: "falls back to all choices for an unknown column",
        input: "mystery",
        expected: SHARED_SORT_CHOICES.map((item) => item.id),
    },
])

test("sortDirectionOptions lists ascending and descending labels", () => {
    // Arrange
    const expected = [
        { id: "asc", label: "Ascending ↑" },
        { id: "desc", label: "Descending ↓" },
    ]

    // Act
    const actual = model.sortDirectionOptions()

    // Assert
    assert.deepEqual(actual, expected)
})

unitCases("message", (error: unknown) => model.message(error), [
    { name: "uses an Error message", input: new Error("boom"), expected: "boom" },
    { name: "uses a message-like object", input: { message: "object boom" }, expected: "object boom" },
    { name: "stringifies a primitive", input: "plain", expected: "plain" },
    { name: "stringifies null", input: null, expected: "null" },
    { name: "stringifies an object without a message", input: {}, expected: "[object Object]" },
])

unitCases(
    "visibleTasks",
    (input: { tasks: BoardTask[]; status: string; filter: string }) =>
        model.visibleTasks(input.tasks, input.status, input.filter).map((item) => item.id),
    [
        {
            name: "filters by status",
            input: {
                tasks: [
                    task("T-0001", { title: "Alpha", owner: "worker" }),
                    task("T-0002", { title: "Beta", owner: "reviewer" }),
                    task("T-0003", { title: "Gamma", status: "doing" }),
                ],
                status: "ready",
                filter: "",
            },
            expected: ["T-0001", "T-0002"],
        },
        {
            name: "matches the owner case-insensitively with trimmed input",
            input: {
                tasks: [
                    task("T-0001", { title: "Alpha", owner: "worker" }),
                    task("T-0002", { title: "Beta", owner: "reviewer" }),
                ],
                status: "ready",
                filter: " WORKER ",
            },
            expected: ["T-0001"],
        },
        {
            name: "matches the task id",
            input: {
                tasks: [task("T-0001", { title: "Alpha" }), task("T-0002", { title: "Beta" })],
                status: "ready",
                filter: "0002",
            },
            expected: ["T-0002"],
        },
        {
            name: "matches a query within another status",
            input: {
                tasks: [task("T-0001", { title: "Alpha" }), task("T-0003", { title: "Gamma", status: "doing" })],
                status: "doing",
                filter: "gamma",
            },
            expected: ["T-0003"],
        },
    ],
)

unitCases("statusTone", (status: string) => model.statusTone(status), [
    { name: "doing", input: "doing", expected: "status-info" },
    { name: "review", input: "review", expected: "text-base" },
    { name: "done", input: "done", expected: "status-success" },
    { name: "blocked", input: "blocked", expected: "status-danger" },
    { name: "cancelled", input: "cancelled", expected: "text-weak" },
    { name: "ready", input: "ready", expected: "text-base" },
    { name: "unknown", input: "mystery", expected: "text-base" },
])

unitCases("riskRole", (risk: string | undefined) => model.riskRole(risk), [
    { name: "risky", input: "risky", expected: "danger" },
    { name: "standard", input: "standard", expected: "info" },
    { name: "trivial", input: "trivial", expected: "success" },
    { name: "unknown", input: "high", expected: "neutral" },
    { name: "undefined", input: undefined, expected: "neutral" },
])

unitCases("riskColor", (risk: string | undefined) => model.riskColor(risk), [
    { name: "risky", input: "risky", expected: "var(--status-danger)" },
    { name: "standard", input: "standard", expected: "var(--status-info)" },
    { name: "trivial", input: "trivial", expected: "var(--status-success)" },
    { name: "high", input: "high", expected: "var(--text-weak)" },
    { name: "low", input: "low", expected: "var(--text-weak)" },
    { name: "undefined", input: undefined, expected: "var(--text-weak)" },
])

test("design tokens: exposes reviewed OKLCH roles, type scale, spacing, radius, targets, and states", () => {
    // Arrange
    const tokens = (
        model as unknown as {
            PANEL_DESIGN_TOKENS: {
                palette: { dark: Record<string, string>; light: Record<string, string> }
                roles: { dark: Record<string, string>; light: Record<string, string> }
                typography: Record<string, Record<string, number>>
                type: { scale: number[]; weights: number[]; lineHeights: Record<string, number> }
                spacing: Record<string, number>
                radius: Record<string, number>
                radiusScale: number[]
                border: { hairline: number }
                column: Record<string, number>
                columnsMinHeight: number
                targets: { desktop: number; touch: number }
                elevation: { card: number; overlay: number }
                interaction: Record<string, Record<string, string | number>>
            }
        }
    ).PANEL_DESIGN_TOKENS

    // Act
    const contract = {
        dark: tokens.palette.dark,
        light: tokens.palette.light,
        roles: { dark: Object.keys(tokens.roles.dark).length, light: Object.keys(tokens.roles.light).length },
        typography: tokens.typography,
        typeScale: tokens.type.scale,
        weights: tokens.type.weights,
        lineHeights: tokens.type.lineHeights,
        spacing: tokens.spacing,
        radius: tokens.radius,
        radiusScale: tokens.radiusScale,
        hairline: tokens.border.hairline,
        column: tokens.column,
        columnsMinHeight: tokens.columnsMinHeight,
        targets: tokens.targets,
        elevation: tokens.elevation,
        states: Object.keys(tokens.interaction),
    }

    // Assert
    assert.deepEqual(contract.dark, {
        bg: "oklch(0.16 0.02 258)",
        panel: "oklch(0.20 0.02 258)",
        raise: "oklch(0.24 0.022 258)",
        pop: "oklch(0.24 0.022 258)",
        line: "oklch(0.36 0.025 258)",
        lineStrong: "oklch(0.60 0.04 255)",
        text: "oklch(0.95 0.01 250)",
        textMuted: "oklch(0.80 0.02 252)",
        textWeak: "oklch(0.70 0.025 252)",
        run: "oklch(0.52 0.20 258)",
        review: "oklch(0.80 0.12 240)",
        danger: "oklch(0.78 0.15 20)",
        success: "oklch(0.82 0.14 150)",
        solid: "oklch(0.52 0.20 258)",
        onSolid: "oklch(0.99 0 0)",
    })
    assert.deepEqual(contract.light, {
        bg: "oklch(0.97 0.008 250)",
        panel: "oklch(1 0 0)",
        raise: "oklch(1 0 0)",
        pop: "oklch(1 0 0)",
        line: "oklch(0.88 0.015 250)",
        lineStrong: "oklch(0.58 0.03 255)",
        text: "oklch(0.22 0.03 258)",
        textMuted: "oklch(0.42 0.03 255)",
        textWeak: "oklch(0.50 0.03 255)",
        run: "oklch(0.50 0.20 258)",
        review: "oklch(0.48 0.15 250)",
        danger: "oklch(0.47 0.15 25)",
        success: "oklch(0.47 0.12 150)",
        solid: "oklch(0.50 0.20 258)",
        onSolid: "oklch(1 0 0)",
    })
    assert.deepEqual(contract.roles, { dark: 26, light: 25 })
    assert.deepEqual(contract.typography, {
        body: { size: 14, lineHeight: 20 },
        header: { size: 20, lineHeight: 24, weight: 600 },
        detailTitle: { size: 25, lineHeight: 30, weight: 600 },
        columnTitle: { size: 16, lineHeight: 24, weight: 600 },
        cardTitle: { size: 14, lineHeight: 20, weight: 600 },
        meta: { size: 12, lineHeight: 18 },
        sectionTitle: { size: 14, lineHeight: 20, weight: 600 },
    })
    assert.deepEqual(contract.typeScale, [12, 14, 16, 20, 25, 31])
    assert.deepEqual(contract.weights, [400, 600, 700])
    assert.deepEqual(contract.lineHeights, { 12: 18, 14: 20, 16: 24, 20: 24, 25: 30, 31: 36 })
    assert.deepEqual(contract.spacing, { xs: 4, sm: 8, md: 12, lg: 16, xl: 24, xxl: 32, xxxl: 48, xxxxl: 64 })
    assert.deepEqual(contract.radius, { card: 8, control: 8, chip: 4, overlay: 12 })
    assert.deepEqual(contract.radiusScale, [4, 8, 12])
    assert.equal(contract.hairline, 1)
    assert.deepEqual(contract.column, { minWidth: 272, gap: 12, pad: 16, compactPad: 12 })
    assert.equal(contract.columnsMinHeight, 192)
    assert.deepEqual(contract.targets, { desktop: 40, touch: 44 })
    assert.deepEqual(contract.elevation, { card: 1, overlay: 2 })
    assert.deepEqual(contract.states, ["default", "hover", "focus", "active", "disabled", "loading", "empty", "error"])
})

unitCases("riskTone", (risk: string | undefined) => model.riskTone(risk), [
    { name: "risky", input: "risky", expected: "status-danger" },
    { name: "standard", input: "standard", expected: "status-info" },
    { name: "trivial", input: "trivial", expected: "status-success" },
    { name: "unknown", input: "high", expected: "text-weak" },
    { name: "undefined", input: undefined, expected: "text-weak" },
])

unitCases("countsLine", (status: BoardStatus) => model.countsLine(status), [
    {
        name: "includes the pause reason and all counts",
        input: {
            paused: true,
            paused_reason: "maintenance",
            counts: { ready: 2, doing: 1, review: 3, blocked: 4, done: 5 },
        },
        expected: "PAUSED · maintenance · 2 ready · 1 in progress · 3 review · 4 blocked · 5 done",
    },
    {
        name: "defaults missing counts to zero",
        input: {},
        expected: "0 ready · 0 in progress · 0 review · 0 blocked · 0 done",
    },
    {
        name: "renders a paused status without a reason",
        input: { paused: true, counts: {} },
        expected: "PAUSED · 0 ready · 0 in progress · 0 review · 0 blocked · 0 done",
    },
    {
        name: "hides an internal pause reason",
        input: { paused: true, paused_reason: "session ses_abc123 at /Users/dev/project", counts: {} },
        expected: "PAUSED · 0 ready · 0 in progress · 0 review · 0 blocked · 0 done",
    },
])

unitCases("loadLine", (status: BoardStatus) => model.loadLine(status), [
    {
        name: "formats wip and capacity",
        input: { wip: { load: 1, max_load: 4, mode: "manual" }, capacity: { reason: "busy" } },
        expected: "load 1/4 (manual) · busy",
    },
    { name: "defaults missing fields", input: {}, expected: "load 0/0 (auto) · " },
    {
        name: "hides an internal capacity reason",
        input: { wip: { load: 1, max_load: 4, mode: "manual" }, capacity: { reason: "sqlite locked /repo" } },
        expected: "load 1/4 (manual) · ",
    },
])

unitCases(
    "tickLine",
    (input: { status: BoardStatus; loop: { session?: string; running?: boolean } | null }) =>
        model.tickLine(input.status, input.loop),
    [
        {
            name: "paused with a reason suppresses the tick",
            input: { status: { paused: true, paused_reason: "operator" }, loop: null },
            expected: "needs tick: suppressed (paused: operator)",
        },
        {
            name: "paused without a reason keeps reasons and loop state",
            input: {
                status: { paused: true, reasons: ["dirty"] },
                loop: { session: "ses_loop", running: true },
            },
            expected: "needs tick: suppressed (paused) · dirty · loop running",
        },
        {
            name: "suggested tick with reasons and idle loop",
            input: {
                status: { needs_tick: true, reasons: ["dirty", "ready"] },
                loop: { session: "ses_loop", running: false },
            },
            expected: "needs tick: yes · dirty; ready · loop idle",
        },
        {
            name: "no tick needed without reasons or loop",
            input: { status: { needs_tick: false }, loop: null },
            expected: "needs tick: no",
        },
        {
            name: "hides internal pause and queued reasons",
            input: {
                status: {
                    paused: false,
                    needs_tick: true,
                    reasons: ["session ses_abc123", "/Users/dev/project", "ready"],
                },
                loop: null,
            },
            expected: "needs tick: yes · ready",
        },
        {
            name: "hides an internal paused reason while keeping safe queued reasons",
            input: {
                status: {
                    paused: true,
                    paused_reason: "sqlite locked /repo",
                    needs_tick: true,
                    reasons: ["dirty"],
                },
                loop: null,
            },
            expected: "needs tick: suppressed (paused) · dirty",
        },
    ],
)

unitCases(
    "orchestratorId",
    (input: { loop: { session?: string; parent?: string } | null; sessionId: string }) =>
        model.orchestratorId(input.loop, input.sessionId),
    [
        {
            name: "picks the parent session",
            input: { loop: { session: "ses_child", parent: "ses_parent" }, sessionId: "ses_child" },
            expected: "ses_parent",
        },
        {
            name: "ignores a parent matching the current session",
            input: { loop: { session: "ses_child", parent: "ses_parent" }, sessionId: "ses_parent" },
            expected: "",
        },
        { name: "returns empty without a loop", input: { loop: null, sessionId: "ses_child" }, expected: "" },
    ],
)

unitCases(
    "orchestratorLabel",
    (input: { loop: { session: string }; sessionId: string }) =>
        model.orchestratorLabel(input.loop, input.sessionId, "Open orchestrator", "Return to orchestrator"),
    [
        {
            name: "labels the loop session as return",
            input: { loop: { session: "ses_child" }, sessionId: "ses_child" },
            expected: "Return to orchestrator",
        },
        {
            name: "labels another session as open",
            input: { loop: { session: "ses_child" }, sessionId: "ses_parent" },
            expected: "Open orchestrator",
        },
    ],
)

unitCases("deliveryStack", (delivery: BoardTask["delivery"]) => model.deliveryStack(delivery), [
    { name: "empty without delivery", input: undefined, expected: "" },
    { name: "empty without a stack parent", input: { base_branch: "dev" }, expected: "" },
    {
        name: "formats base branch and stack order",
        input: { stack_parent_id: "T-0000", stack_order: 2, base_branch: "dev" },
        expected: "base dev · stack T-0000 #2",
    },
    {
        name: "uses placeholders for missing base and order",
        input: { stack_parent_id: "T-0000" },
        expected: "base ? · stack T-0000 #?",
    },
])

unitCases("detailMetaRows", (item: BoardTask) => model.detailMetaRows(item), [
    {
        name: "summarizes a full task without duplicating delivery fields",
        input: task("T-0001", {
            owner: "worker",
            parent_id: "T-0000",
            lease_until: "2026-01-02T03:04:05Z",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-02T00:00:00Z",
            completed_at: "2026-01-03T00:00:00Z",
            integrated_at: "2026-01-04T00:00:00Z",
            sync_reference: "#24",
            branch: "task/full",
            touches: ["plugin/gui/view.js", "plugin/src/tui.tsx"],
            attempts: 3,
            delivery: {
                url: "https://example.test/pr/1",
                checks_passing: 2,
                checks_total: 3,
                checks_pending: 1,
                checks_failing: 4,
                review_state: "fleet_approved",
                merged: true,
                stack_parent_id: "T-0000",
                stack_order: 2,
                base_branch: "dev",
            },
        }),
        expected: [
            ["Priority", "P2"],
            ["Size", "M"],
            ["Risk", "standard"],
            ["Parent", "T-0000"],
            ["Owner", "worker"],
            ["Lease", "2026-01-02 03:04:05"],
            ["Created", "2026-01-01 00:00:00"],
            ["Updated", "2026-01-02 00:00:00"],
            ["Completed", "2026-01-03 00:00:00"],
            ["Integrated", "2026-01-04 00:00:00"],
            ["Head", "—"],
            ["Branch", "task/full"],
            ["Touches", "plugin/gui/view.js, plugin/src/tui.tsx"],
            ["Attempts", "3"],
            ["Remote reference", "#24"],
        ],
    },
    {
        name: "renders placeholders for a sparse task",
        input: task("T-0002", { size: undefined, risk: undefined }),
        expected: [
            ["Priority", "P2"],
            ["Size", "—"],
            ["Risk", "—"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "—"],
            ["Updated", "—"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Head", "—"],
            ["Branch", "—"],
            ["Touches", "—"],
            ["Attempts", "—"],
            ["Remote reference", "—"],
        ],
    },
    {
        name: "keeps delivery facts out of metadata for an empty delivery payload",
        input: task("T-0001", { delivery: {} }),
        expected: [
            ["Priority", "P2"],
            ["Size", "M"],
            ["Risk", "standard"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "—"],
            ["Updated", "—"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Head", "—"],
            ["Branch", "—"],
            ["Touches", "—"],
            ["Attempts", "—"],
            ["Remote reference", "—"],
        ],
    },
    {
        name: "truncates a long head commit and shows its full value under sixteen characters",
        input: { ...task("T-0001"), head_sha: "abcdef1234567890abcdef" } as BoardTask,
        expected: [
            ["Priority", "P2"],
            ["Size", "M"],
            ["Risk", "standard"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "—"],
            ["Updated", "—"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Head", "abcdef123456789…"],
            ["Branch", "—"],
            ["Touches", "—"],
            ["Attempts", "—"],
            ["Remote reference", "—"],
        ],
    },
    {
        name: "keeps a short head commit unchanged",
        input: { ...task("T-0001"), head_sha: "abcdef1234567890" } as BoardTask,
        expected: [
            ["Priority", "P2"],
            ["Size", "M"],
            ["Risk", "standard"],
            ["Parent", "—"],
            ["Owner", "—"],
            ["Lease", "—"],
            ["Created", "—"],
            ["Updated", "—"],
            ["Completed", "—"],
            ["Integrated", "—"],
            ["Head", "abcdef1234567890"],
            ["Branch", "—"],
            ["Touches", "—"],
            ["Attempts", "—"],
            ["Remote reference", "—"],
        ],
    },
])

unitCases("detailMetaGroups", (item: BoardTask) => model.detailMetaGroups(item, item.id), [
    {
        name: "groups shared metadata rows and links a parent task",
        input: task("T-0001", { parent_id: "T-0000", touches: ["a.ts"] }),
        expected: [
            {
                id: "task",
                title: "Task",
                rows: [
                    { id: "priority", label: "Priority", value: "P2", linkId: "" },
                    { id: "size", label: "Size", value: "M", linkId: "" },
                    { id: "risk", label: "Risk", value: "standard", linkId: "" },
                    { id: "parent", label: "Parent", value: "T-0000", linkId: "T-0000" },
                    { id: "owner", label: "Owner", value: "—", linkId: "" },
                    { id: "lease", label: "Lease", value: "—", linkId: "" },
                ],
            },
            {
                id: "timeline",
                title: "Timeline",
                rows: [
                    { id: "created", label: "Created", value: "—", linkId: "" },
                    { id: "updated", label: "Updated", value: "—", linkId: "" },
                    { id: "completed", label: "Completed", value: "—", linkId: "" },
                    { id: "integrated", label: "Integrated", value: "—", linkId: "" },
                ],
            },
            {
                id: "code",
                title: "Code",
                rows: [
                    { id: "head", label: "Head", value: "—", linkId: "" },
                    { id: "branch", label: "Branch", value: "—", linkId: "" },
                    { id: "touches", label: "Touches", value: "a.ts", linkId: "", items: ["a.ts"] },
                ],
            },
            {
                id: "tracking",
                title: "Tracking",
                rows: [
                    { id: "attempts", label: "Attempts", value: "—", linkId: "" },
                    { id: "remote_reference", label: "Remote reference", value: "—", linkId: "" },
                ],
            },
        ],
    },
    {
        name: "omits a parent link when it points at the current task",
        input: task("T-0001", { parent_id: "T-0001" }),
        expected: [
            {
                id: "task",
                title: "Task",
                rows: [
                    { id: "priority", label: "Priority", value: "P2", linkId: "" },
                    { id: "size", label: "Size", value: "M", linkId: "" },
                    { id: "risk", label: "Risk", value: "standard", linkId: "" },
                    { id: "parent", label: "Parent", value: "T-0001", linkId: "" },
                    { id: "owner", label: "Owner", value: "—", linkId: "" },
                    { id: "lease", label: "Lease", value: "—", linkId: "" },
                ],
            },
            {
                id: "timeline",
                title: "Timeline",
                rows: [
                    { id: "created", label: "Created", value: "—", linkId: "" },
                    { id: "updated", label: "Updated", value: "—", linkId: "" },
                    { id: "completed", label: "Completed", value: "—", linkId: "" },
                    { id: "integrated", label: "Integrated", value: "—", linkId: "" },
                ],
            },
            {
                id: "code",
                title: "Code",
                rows: [
                    { id: "head", label: "Head", value: "—", linkId: "" },
                    { id: "branch", label: "Branch", value: "—", linkId: "" },
                    { id: "touches", label: "Touches", value: "—", linkId: "", items: [] },
                ],
            },
            {
                id: "tracking",
                title: "Tracking",
                rows: [
                    { id: "attempts", label: "Attempts", value: "—", linkId: "" },
                    { id: "remote_reference", label: "Remote reference", value: "—", linkId: "" },
                ],
            },
        ],
    },
])

unitCases("visibleText", (value: unknown) => model.visibleText(value), [
    { name: "keeps visible text", input: "  risky ", expected: "risky" },
    { name: "drops undefined", input: undefined, expected: "" },
    { name: "drops non-string values", input: 7, expected: "" },
    { name: "drops whitespace and no-break spaces", input: " \u00a0\t ", expected: "" },
    { name: "drops zero-width and format characters", input: "\u200b\ufeff\u2060\u200d", expected: "" },
    { name: "drops control characters", input: "\u0000\u0007", expected: "" },
    { name: "strips invisible characters around visible text", input: "\u200bS\ufeff", expected: "S" },
])

unitCases(
    "cardModel",
    (item: BoardTask) => {
        const card = model.cardModel(item)
        return {
            id: card.id,
            title: card.title,
            size: card.size,
            risk: card.risk,
            priority: card.priority,
            riskColor: card.riskColor,
            flags: card.flags,
            blocked: card.blocked,
        }
    },
    [
        {
            name: "renders flags for ownership, dependencies, reviews, lease, integration, pull requests, and stacks",
            input: task("T-0001", {
                owner: "worker",
                deps: ["T-0000"],
                review_count: 2,
                approvals: 1,
                lease_expired: true,
                integrated_at: "2026-01-01",
                blocked_reason: "waiting",
                delivery: {
                    pull_request_number: 42,
                    checks_state: "success",
                    review_state: "fleet_approved",
                    stack_parent_id: "T-0000",
                    stack_order: 2,
                    base_branch: "dev",
                },
            }),
            expected: {
                id: "T-0001",
                title: "Task T-0001",
                size: "M",
                risk: "standard",
                priority: "P2",
                riskColor: "var(--status-info)",
                flags: "worker · review 1/2 · lease expired · integrated · CI success · review approved · base dev · stack T-0000 #2",
                blocked: "Blocked: waiting",
            },
        },
        {
            name: "renders cancelled blockers",
            input: task("T-0002", { status: "cancelled", blocked_reason: "duplicate" }),
            expected: {
                id: "T-0002",
                title: "Task T-0002",
                size: "M",
                risk: "standard",
                priority: "P2",
                riskColor: "var(--status-info)",
                flags: "",
                blocked: "Cancelled: duplicate",
            },
        },
        {
            name: "renders the waiting-for-quota marker without blocking",
            input: task("T-0004", {
                status: "review",
                quota_wait: { role: "reviewer", stage: "review", since: "2026-01-01", reason: "exhausted" },
            }),
            expected: {
                id: "T-0004",
                title: "Task T-0004",
                size: "M",
                risk: "standard",
                priority: "P2",
                riskColor: "var(--status-info)",
                flags: "waiting for quota",
                blocked: "",
            },
        },
        {
            name: "omits invisible size and risk and a non-finite priority",
            input: task("T-0005", { size: "\u200b\ufeff", risk: "\u00a0", priority: Number.NaN }),
            expected: {
                id: "T-0005",
                title: "Task T-0005",
                size: "",
                risk: "",
                priority: "",
                riskColor: "var(--text-weak)",
                flags: "",
                blocked: "",
            },
        },
        {
            name: "keeps a zero priority and strips invisible characters from visible chips",
            input: task("T-0006", { size: "\u200bS", risk: "risky\ufeff", priority: 0 }),
            expected: {
                id: "T-0006",
                title: "Task T-0006",
                size: "S",
                risk: "risky",
                priority: "P0",
                riskColor: "var(--status-danger)",
                flags: "",
                blocked: "",
            },
        },
        {
            name: "renders empty flags for a plain task",
            input: task("T-0003"),
            expected: {
                id: "T-0003",
                title: "Task T-0003",
                size: "M",
                risk: "standard",
                priority: "P2",
                riskColor: "var(--status-info)",
                flags: "",
                blocked: "",
            },
        },
        {
            name: "handles a change request without review state and a review count without approvals",
            input: task("T-0001", {
                review_count: 1,
                delivery: { pull_request_number: 7 },
            }),
            expected: {
                id: "T-0001",
                title: "Task T-0001",
                size: "M",
                risk: "standard",
                priority: "P2",
                riskColor: "var(--status-info)",
                flags: "review 0/1 · CI ? · review ?",
                blocked: "",
            },
        },
    ],
)

unitCases("rulesModel", (rules: BoardState["rules"]) => model.rulesModel(rules), [
    {
        name: "loading state",
        input: { rules: [], loading: true, error: "" },
        expected: { loading: true, error: "", empty: false, rules: [] },
    },
    {
        name: "error state",
        input: { rules: [], loading: false, error: "offline" },
        expected: { loading: false, error: "offline", empty: false, rules: [] },
    },
    {
        name: "empty state",
        input: { rules: [], loading: false, error: "" },
        expected: { loading: false, error: "", empty: true, rules: [] },
    },
    {
        name: "populated rules default optional fields",
        input: {
            rules: [
                { id: "R-0001", title: "Coverage", text: "100%", severity: "must", kind: "requirement" },
                { id: "R-0002", title: "Defaults" },
            ],
            loading: false,
            error: "",
        },
        expected: {
            loading: false,
            error: "",
            empty: false,
            rules: [
                {
                    id: "R-0001",
                    title: "Coverage",
                    meta: "must · requirement",
                    severity: "must",
                    kind: "requirement",
                    enforcement: "",
                    check: "",
                    scope: [],
                    scopeLabel: "repo-wide",
                    source: "",
                    sourceTask: "",
                    preventionTask: "",
                    active: true,
                    archived: false,
                    text: "100%",
                },
                {
                    id: "R-0002",
                    title: "Defaults",
                    meta: "should · requirement",
                    severity: "should",
                    kind: "requirement",
                    enforcement: "",
                    check: "",
                    scope: [],
                    scopeLabel: "repo-wide",
                    source: "",
                    sourceTask: "",
                    preventionTask: "",
                    active: true,
                    archived: false,
                    text: "",
                },
            ],
        },
    },
    {
        name: "populated rules preserve scope, check, source, enforcement, and active metadata",
        input: {
            rules: [
                {
                    id: "R-0003",
                    title: "Full rule",
                    text: "Run checks.",
                    severity: "must",
                    kind: "policy",
                    enforcement: "command",
                    check: "npm test",
                    scope: ["plugin/gui", "plugin/test"],
                    source: "bug",
                    source_task: "T-0002",
                    prevention_task: "T-0003",
                    active: false,
                },
            ],
            loading: false,
            error: "",
        },
        expected: {
            loading: false,
            error: "",
            empty: false,
            rules: [
                {
                    id: "R-0003",
                    title: "Full rule",
                    meta: "must · policy",
                    severity: "must",
                    kind: "policy",
                    enforcement: "command",
                    check: "npm test",
                    scope: ["plugin/gui", "plugin/test"],
                    scopeLabel: "plugin/gui, plugin/test",
                    source: "bug",
                    sourceTask: "T-0002",
                    preventionTask: "T-0003",
                    active: false,
                    archived: true,
                    text: "Run checks.",
                },
            ],
        },
    },
])

unitCases("glossaryModel", (glossary: BoardState["glossary"]) => model.glossaryModel(glossary), [
    {
        name: "loading state",
        input: { terms: [], loading: true, error: "" },
        expected: { loading: true, error: "", empty: false, terms: [] },
    },
    {
        name: "error state suppresses terms",
        input: {
            terms: [{ term: "agent", definition: "Prompt file." }],
            loading: false,
            error: "offline",
        },
        expected: { loading: false, error: "offline", empty: false, terms: [] },
    },
    {
        name: "empty state",
        input: { terms: [], loading: false, error: "" },
        expected: { loading: false, error: "", empty: true, terms: [] },
    },
    {
        name: "filters archived terms",
        input: {
            terms: [{ term: "retired", definition: "Old meaning.", aliases: ["legacy"], status: "archived" }],
            loading: false,
            error: "",
        },
        expected: { loading: false, error: "", empty: true, terms: [] },
    },
    {
        name: "sorts terms, defaults aliases, filters archived, and maps avoid labels",
        input: {
            terms: [
                {
                    term: "workspace",
                    definition: "Shared root.",
                    aliases: ["working directory", "project root"],
                },
                { term: "Board", definition: "Task store." },
                { term: "agent", definition: "Prompt file.", aliases: ["bot", "assistant"] },
                { term: "retired", definition: "Old meaning.", aliases: ["old"], status: "archived" },
            ],
            loading: false,
            error: "",
        },
        expected: {
            loading: false,
            error: "",
            empty: false,
            terms: [
                {
                    term: "agent",
                    definition: "Prompt file.",
                    aliases: ["bot", "assistant"],
                    avoid: "avoid: bot, assistant",
                },
                { term: "Board", definition: "Task store.", aliases: [], avoid: "" },
                {
                    term: "workspace",
                    definition: "Shared root.",
                    aliases: ["working directory", "project root"],
                    avoid: "avoid: working directory, project root",
                },
            ],
        },
    },
])

// Contract parity: the board GUI projection must expose the same terms, alias
// lists, ordering, empty state, and error semantics as the shared projector.
test("glossaryModel parity: ready rows match projectGlossary", () => {
    // Arrange
    const rows: BoardGlossaryTerm[] = [
        { term: "workspace", definition: "Shared root.", aliases: ["working directory"] },
        { term: "Board", definition: "Task store." },
        { term: "retired", definition: "Old meaning.", aliases: ["old"], status: "archived" },
    ]
    const shared = projectGlossary(rows)

    // Act
    const projected = model.glossaryModel({ open: true, terms: rows, loading: false, error: "" })

    // Assert
    assert.equal(projected.empty, shared.state === "empty")
    assert.equal(projected.error, shared.error ?? "")
    assert.deepEqual(
        projected.terms,
        shared.entries.map((entry) => ({
            term: entry.term,
            definition: entry.definition,
            aliases: [...entry.aliases],
            avoid: entry.aliases.length > 0 ? `avoid: ${entry.aliases.join(", ")}` : "",
        })),
    )
})

test("glossaryModel parity: archived-only rows are empty like projectGlossary", () => {
    // Arrange
    const rows: BoardGlossaryTerm[] = [
        { term: "retired", definition: "Old meaning.", aliases: ["old"], status: "archived" },
    ]
    const shared = projectGlossary(rows)

    // Act
    const projected = model.glossaryModel({ open: true, terms: rows, loading: false, error: "" })

    // Assert
    assert.equal(shared.state, "empty")
    assert.deepEqual(projected, { loading: false, error: "", empty: true, terms: [] })
})

test("glossaryModel parity: query errors drop terms like projectGlossary", () => {
    // Arrange
    const rows: BoardGlossaryTerm[] = [{ term: "board", definition: "Task store." }]
    const shared = projectGlossary(rows, "Glossary query failed.")

    // Act
    const projected = model.glossaryModel({ open: true, terms: rows, loading: false, error: "Glossary query failed." })

    // Assert
    assert.equal(shared.state, "error")
    assert.deepEqual(projected, { loading: false, error: "Glossary query failed.", empty: false, terms: [] })
})

unitCases(
    "detailTrail",
    (input: { history: string[]; current: string; tasks: BoardTask[] }) =>
        model.detailTrail(input.history, input.current, input.tasks),
    [
        {
            name: "resolves known tasks and falls back for unknown links",
            input: { history: ["T-0000"], current: "T-0001", tasks: [task("T-0001", { title: "Known" })] },
            expected: [
                { id: "T-0000", title: "T-0000", status: "unknown" },
                { id: "T-0001", title: "Known", status: "ready" },
            ],
        },
        { name: "empty without history or current", input: { history: [], current: "", tasks: [] }, expected: [] },
    ],
)

unitCases("taskLinkOf", (input: { tasks: BoardTask[]; id: string }) => model.taskLinkOf(input.tasks, input.id), [
    {
        name: "resolves a known task",
        input: { tasks: [task("T-0001", { title: "Known" })], id: "T-0001" },
        expected: { id: "T-0001", title: "Known", status: "ready" },
    },
    {
        name: "falls back for an unknown id",
        input: { tasks: [], id: "T-0404" },
        expected: { id: "T-0404", title: "T-0404", status: "unknown" },
    },
])

const fullDetailTask = task("T-0001", {
    blocked_reason: "waiting",
    acceptance: "line one\nline two",
    checkpoint: { note: "markdown" } as unknown as string,
    body: "body line",
    deps: ["T-0000", "T-0002"],
    children: [{ id: "T-0003", title: "Child", status: "ready" }],
    reviews: [{ verdict: "APPROVE", model_family: "primary", summary: "looks good" }],
    verifications: [{ status: "PASS", evidence: "tests pass" }],
    delivery: {
        url: "https://example.test/pr/1",
        pull_request_number: 7,
        checks_state: "success",
        checks_passing: 2,
        checks_total: 3,
        checks_pending: 1,
        checks_failing: 0,
        review_state: "fleet_approved",
    },
    sync_reference: "#24",
    attachments: [
        {
            id: "att1",
            display_name: "notes.txt",
            media_type: "text/plain",
            byte_size: 2048,
            storage_path: ".fleet/attachments/notes.txt",
            sha256: "abc",
        },
    ],
    events: Array.from({ length: 12 }, (_, index) => ({
        at: `t${index}`,
        kind: "event",
        actor: index % 2 === 0 ? "worker" : undefined,
    })),
})

unitCases(
    "detailSections checkpoint timeline",
    (checkpoint: string): unknown =>
        model.detailSections(task("T-0001", { checkpoint }), []).find((section) => section.key === "checkpoint"),
    [
        {
            name: "splits a multi-entry log after leading blank lines into timestamped entries",
            input: "\n[2026-01-02T03:04:05Z] First step\nmore detail\n\n[2026-01-02T05:06:07Z] Second step\n",
            expected: {
                key: "checkpoint",
                title: "Checkpoint timeline",
                entries: [
                    { at: "2026-01-02 03:04:05", lines: ["First step", "more detail"] },
                    { at: "2026-01-02 05:06:07", lines: ["Second step"] },
                ],
            },
        },
        {
            name: "keeps CRLF entries separate and strips carriage returns from a multiline note",
            input: "[2026-01-02T03:04:05Z] first\n[2026-01-02T05:06:07Z] multi\r\nline\r\n[2026-01-02T07:08:09Z] last",
            expected: {
                key: "checkpoint",
                title: "Checkpoint timeline",
                entries: [
                    { at: "2026-01-02 03:04:05", lines: ["first"] },
                    { at: "2026-01-02 05:06:07", lines: ["multi", "line"] },
                    { at: "2026-01-02 07:08:09", lines: ["last"] },
                ],
            },
        },
        {
            name: "keeps text before the first stamp, and unstamped text, without a time",
            input: "  \nfree note\n\nsecond paragraph\n[2026-01-02T03:04:05Z] stamped",
            expected: {
                key: "checkpoint",
                title: "Checkpoint timeline",
                entries: [
                    { at: "", lines: ["free note", "", "second paragraph"] },
                    { at: "2026-01-02 03:04:05", lines: ["stamped"] },
                ],
            },
        },
        {
            name: "keeps a stamped entry that has no text",
            input: "[2026-01-02T03:04:05Z]",
            expected: {
                key: "checkpoint",
                title: "Checkpoint timeline",
                entries: [{ at: "2026-01-02 03:04:05", lines: [] }],
            },
        },
        { name: "omits the section for a checkpoint of blank lines", input: "\n  \n", expected: undefined },
    ],
)

unitCases(
    "detailModel chips",
    (overrides: Partial<BoardTask>): unknown =>
        (
            model.detailModel(
                { id: "T-0001", task: task("T-0001", overrides), history: [], loading: false, error: "" },
                [],
            ) as unknown as { chips: unknown }
        ).chips,
    [
        {
            name: "states status, priority, size, and risk",
            input: { status: "blocked", priority: 7, size: "L", risk: "risky" },
            expected: [
                { id: "status", value: "blocked", color: "status-danger" },
                { id: "priority", value: "P7", color: "text-base" },
                { id: "size", value: "L", color: "text-base" },
                { id: "risk", value: "risky", color: "status-danger" },
            ],
        },
        {
            name: "omits a chip whose value is blank",
            input: { status: "ready", priority: Number.NaN, size: "\u200b", risk: "" },
            expected: [{ id: "status", value: "ready", color: "text-base" }],
        },
    ],
)

test("detailSections renders every optional section and trims activity to the latest ten events", () => {
    // Arrange
    const full = fullDetailTask

    // Act
    const sections = model.detailSections(full, [])

    // Assert
    const byKey = new Map(sections.map((section) => [section.key, section]))
    assert.deepEqual(
        sections.map((section) => section.key),
        [
            "blocked",
            "description",
            "dependencies",
            "children",
            "reviews",
            "verification",
            "delivery",
            "sync",
            "acceptance",
            "checkpoint",
            "attachments",
            "events",
        ],
    )
    assert.deepEqual(byKey.get("acceptance")?.lines, ["line one", "line two"])
    assert.deepEqual(byKey.get("dependencies")?.lines, ["T-0000, T-0002"])
    assert.deepEqual(byKey.get("dependencies")?.links, [
        { id: "T-0000", title: "T-0000", status: "unknown" },
        { id: "T-0002", title: "T-0002", status: "unknown" },
    ])
    assert.deepEqual(byKey.get("children")?.lines, ["T-0003 · Child (ready)"])
    assert.deepEqual(byKey.get("children")?.links, [{ id: "T-0003", title: "Child", status: "ready" }])
    assert.deepEqual(byKey.get("reviews")?.lines, ["APPROVE primary · looks good"])
    assert.deepEqual(byKey.get("verification")?.lines, ["PASS · tests pass"])
    assert.deepEqual(byKey.get("delivery")?.lines, [
        "#7 · CI 2/3 success · review approved · merge ?",
        "CI ███████░░░ 2/3  https://example.test/pr/1",
        "2/3 passing · 1 pending · 0 failing · review approved · merge ?",
    ])
    assert.deepEqual(byKey.get("sync"), { key: "sync", title: "Remote sync", lines: ["#24"] })
    assert.deepEqual(byKey.get("attachments"), {
        key: "attachments",
        title: "Attachments",
        lines: ["att1 · notes.txt · text/plain · 2.0 KiB"],
    })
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
})

test("detailSections resolves dependency links against the loaded board tasks", () => {
    // Arrange
    const full = fullDetailTask
    const tasks = [task("T-0000", { title: "Dependency", status: "done" })]

    // Act
    const sections = model.detailSections(full, tasks)

    // Assert
    const dependencies = sections.find((section) => section.key === "dependencies")
    assert.deepEqual(dependencies?.links, [
        { id: "T-0000", title: "Dependency", status: "done" },
        { id: "T-0002", title: "T-0002", status: "unknown" },
    ])
})

test("detailSections renders full delivery facts in the Delivery section including stacked metadata", () => {
    // Arrange
    const stacked = task("T-0002", {
        delivery: {
            checks_passing: 1,
            checks_total: 2,
            checks_pending: 0,
            checks_failing: 0,
            review_state: "fleet_approved",
            merged: true,
            stack_parent_id: "T-0000",
            stack_order: 1,
            base_branch: "dev",
        },
    })

    // Act
    const sections = model.detailSections(stacked, [])

    // Assert
    assert.deepEqual(sections, [
        {
            key: "delivery",
            title: "Delivery",
            lines: [
                "change request · CI 1/2 ? · review approved · merge ?",
                "CI █████░░░░░ 1/2",
                "1/2 passing · 0 pending · 0 failing · review approved · merge MERGED",
                "base dev · stack T-0000 #1",
            ],
        },
    ])
})

test("detailSections returns no sections for a bare task", () => {
    // Arrange
    const bare = task("T-0003")

    // Act
    const sections = model.detailSections(bare, [])

    // Assert
    assert.deepEqual(sections, [])
})

test("detailSections falls back for delivery placeholders and events without metadata", () => {
    // Arrange
    const item = task("T-0001", {
        delivery: {},
        events: [{ kind: "created" }],
    })

    // Act
    const sections = model.detailSections(item, [])

    // Assert
    assert.deepEqual(sections, [
        {
            key: "delivery",
            title: "Delivery",
            lines: [
                "change request · CI 0/0 ? · review ? · merge ?",
                "CI ░░░░░░░░░░ —",
                "0/0 passing · 0 pending · 0 failing · review ? · merge ?",
            ],
        },
        { key: "events", title: "Activity", lines: ["created"] },
    ])
})

unitCases(
    "detailModel",
    (input: { detail: BoardState["detail"]; tasks: BoardTask[] }) => {
        const projected = model.detailModel(input.detail, input.tasks)
        return {
            title: projected?.title,
            statusLine: projected?.statusLine,
            riskColor: projected?.riskColor,
            statusColor: projected?.statusColor,
            canBack: projected?.canBack,
            trailLength: projected?.trail.length,
        }
    },
    [
        {
            name: "projects a loaded task with metadata and history",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", { title: "Known", status: "doing" }),
                    history: ["T-0000"],
                    loading: false,
                    error: "",
                },
                tasks: [task("T-0001", { title: "Known", status: "doing" })],
            },
            expected: {
                title: "Known",
                statusLine: "doing · P2 · M/standard",
                riskColor: "var(--status-info)",
                statusColor: "status-info",
                canBack: true,
                trailLength: 2,
            },
        },
        {
            name: "projects a loading task without a task body",
            input: {
                detail: { id: "T-0002", task: null, history: [], loading: true, error: "" },
                tasks: [],
            },
            expected: {
                title: "T-0002",
                statusLine: "",
                riskColor: "text-base",
                statusColor: "text-base",
                canBack: false,
                trailLength: 1,
            },
        },
        {
            name: "renders placeholder size and risk for a sparse task",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", { size: undefined, risk: undefined }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [task("T-0001", { size: undefined, risk: undefined })],
            },
            expected: {
                title: "Task T-0001",
                statusLine: "ready · P2 · ?/?",
                riskColor: "var(--text-weak)",
                statusColor: "text-base",
                canBack: false,
                trailLength: 1,
            },
        },
    ],
)

unitCases("versionLabel", (status: BoardStatus) => model.versionLabel(status), [
    {
        name: "renders full plugin, engine, and protocol versions",
        input: { plugin_version: "0.8.23", engine_version: "0.8.1", engine_protocol: 12 },
        expected: "plugin 0.8.23 · engine 0.8.1 · protocol 12",
    },
    {
        name: "trims versions and preserves a zero protocol",
        input: { plugin_version: " 0.8.23 ", engine_version: "   ", engine_protocol: 0 },
        expected: "plugin 0.8.23 · engine ? · protocol 0",
    },
    {
        name: "falls back for missing version metadata",
        input: {},
        expected: "plugin ? · engine ? · protocol ?",
    },
])

unitCases(
    "detailModel review and links",
    (input: { detail: BoardState["detail"]; tasks: BoardTask[] }) => {
        const projected = model.detailModel(input.detail, input.tasks)
        return {
            reviewSummary: projected?.reviewSummary,
            links: projected?.meta
                .filter((row) => row.linkId !== "")
                .map(({ label, value, linkId }) => ({
                    label,
                    value,
                    linkId,
                })),
        }
    },
    [
        {
            name: "summarizes verified approvals and links the parent task",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", {
                        parent_id: "T-0000",
                        approvals: 1,
                        review_count: 2,
                        verify_required: true,
                        verified: true,
                    }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: {
                reviewSummary: "1/2 approvals · verified",
                links: [{ label: "Parent", value: "T-0000", linkId: "T-0000" }],
            },
        },
        {
            name: "marks verification required and defaults missing approval counts",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", {
                        parent_id: "T-0002",
                        verify_required: true,
                        verified: false,
                    }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: {
                reviewSummary: "verification required",
                links: [{ label: "Parent", value: "T-0002", linkId: "T-0002" }],
            },
        },
        {
            name: "omits verification and parent links when not applicable",
            input: {
                detail: { id: "T-0001", task: task("T-0001"), history: [], loading: false, error: "" },
                tasks: [],
            },
            expected: { reviewSummary: "—", links: [] },
        },
        {
            name: "does not link a task to itself as its own parent",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", { parent_id: "T-0001" }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: { reviewSummary: "—", links: [] },
        },
    ],
)

unitCases(
    "detailModel delivery stages",
    (input: { detail: BoardState["detail"]; tasks: BoardTask[] }) => {
        const projected = model.detailModel(input.detail, input.tasks)
        return {
            ciSummary: projected?.ciSummary,
            mergeSummary: projected?.mergeSummary,
        }
    },
    [
        {
            name: "projects CI passing counts and merge state from delivery",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", {
                        delivery: {
                            checks_state: "success",
                            checks_passing: 2,
                            checks_total: 3,
                            merged: true,
                        } as unknown as BoardTask["delivery"],
                    }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: { ciSummary: "2/3 success", mergeSummary: "Merged" },
        },
        {
            name: "projects mergeable fallback when delivery is not merged",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", {
                        delivery: {
                            checks_state: "failure",
                            checks_passing: 1,
                            checks_total: 2,
                            mergeable: "MERGEABLE",
                        } as unknown as BoardTask["delivery"],
                    }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: { ciSummary: "1/2 failure", mergeSummary: "MERGEABLE" },
        },
        {
            name: "handles an incomplete delivery payload and merge-state fallback",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", {
                        delivery: { merge_state: "BLOCKED" } as unknown as BoardTask["delivery"],
                    }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: { ciSummary: "0/0 ?", mergeSummary: "BLOCKED" },
        },
        {
            name: "uses an em dash merge fallback for an empty delivery payload",
            input: {
                detail: {
                    id: "T-0001",
                    task: task("T-0001", { delivery: {} as unknown as BoardTask["delivery"] }),
                    history: [],
                    loading: false,
                    error: "",
                },
                tasks: [],
            },
            expected: { ciSummary: "0/0 ?", mergeSummary: "—" },
        },
        {
            name: "uses em dash placeholders only without delivery",
            input: {
                detail: { id: "T-0001", task: task("T-0001"), history: [], loading: false, error: "" },
                tasks: [],
            },
            expected: { ciSummary: "—", mergeSummary: "—" },
        },
    ],
)

test("boardModel records touch targets in the memo version when requested", () => {
    // Arrange
    const state = widthState({ placement: "popup", touchTargets: true })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:touch")
    assert.equal(projected.touchTargets, true)
    assert.equal(projected.placement, "popup")
})

unitCases(
    "preferredView",
    (input: { mode: string; surface: { narrow: boolean; hasShellTab: boolean } }) =>
        model.preferredView(input.mode, input.surface),
    [
        {
            name: "keeps side mode on a supported layout",
            input: { mode: "side", surface: { narrow: false, hasShellTab: true } },
            expected: { mode: "side", forced: false },
        },
        {
            name: "keeps popup mode on a supported layout",
            input: { mode: "popup", surface: { narrow: false, hasShellTab: true } },
            expected: { mode: "popup", forced: false },
        },
        {
            name: "forces popup on a narrow layout",
            input: { mode: "side", surface: { narrow: true, hasShellTab: true } },
            expected: { mode: "popup", forced: true },
        },
        {
            name: "forces popup when the session has no shell tab",
            input: { mode: "side", surface: { narrow: false, hasShellTab: false } },
            expected: { mode: "popup", forced: true },
        },
    ],
)

unitCases(
    "toggledView",
    (input: { mode: string; surface: { narrow: boolean; hasShellTab: boolean } }) =>
        model.toggledView(input.mode, input.surface),
    [
        {
            name: "toggles side to popup",
            input: { mode: "side", surface: { narrow: false, hasShellTab: true } },
            expected: { mode: "popup", forced: false },
        },
        {
            name: "toggles popup to side",
            input: { mode: "popup", surface: { narrow: false, hasShellTab: true } },
            expected: { mode: "side", forced: false },
        },
        {
            name: "forces popup when the layout has no shell tab",
            input: { mode: "side", surface: { narrow: false, hasShellTab: false } },
            expected: { mode: "popup", forced: true },
        },
    ],
)

test("initialBoardState returns the idle in-process board projection", () => {
    // Arrange
    const expected = {
        tasks: [],
        status: null,
        loop: null,
        loaded: false,
        refreshing: false,
        restarting: false,
        fleetMissing: false,
        filter: "",
        tagFilters: { board: [], lanes: {} },
        sort: defaultSortFixture(),
        detail: { id: "", task: null, history: [], loading: false, error: "" },
        rules: { open: false, rules: [], loading: false, error: "" },
        glossary: { open: false, terms: [], loading: false, error: "" },
        viewMode: "side",
        sessionId: "",
        placement: "side",
        error: "",
        notice: "",
        displayView: "list",
        lane: "",
        collapsed: ["done", "cancelled"],
        riskFilter: false,
        detailTab: "overview",
    }

    // Act
    const state = model.initialBoardState()

    // Assert
    assert.deepEqual(state, expected)
})

test("boardModel projects canonical Fleet loop status for paused, running, idle, and absent loops", () => {
    // Arrange
    const cases = [
        {
            name: "paused",
            overrides: { status: { paused: true }, loop: { session: "ses_loop", running: true } },
            expected: "Fleet loop paused",
        },
        {
            name: "running",
            overrides: { status: { paused: false }, loop: { session: "ses_loop", running: true } },
            expected: "Fleet loop running",
        },
        {
            name: "idle",
            overrides: { status: { paused: false }, loop: { session: "ses_loop", running: false } },
            expected: "Fleet loop idle",
        },
        { name: "absent", overrides: { status: { paused: false }, loop: null }, expected: "No Fleet loop" },
    ]

    // Act
    const actual = cases.map(
        (entry) => (project(readyState(entry.overrides as never), 0) as unknown as { loopStatus: string }).loopStatus,
    )

    // Assert
    assert.deepEqual(
        actual,
        cases.map((entry) => entry.expected),
    )
})

test("boardModel projects an idle unloaded board", () => {
    // Arrange
    const state = baseState({ version: 0 })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.version, "0:0")
    assert.equal(projected.canAct, false)
    assert.equal(projected.versionLabel, "")
    assert.equal(projected.loadingText, "Loading board…")
    assert.equal(projected.columns.length, 7)
    assert.equal(projected.columns[0]?.loading, true)
    assert.equal(projected.columns[0]?.countText, "…")
    assert.equal(projected.columns[0]?.empty, false)
    assert.equal(projected.columns[0]?.error, false)
    assert.equal(projected.loading, true)
    assert.equal(projected.matchCount, null)
    assert.equal(projected.filterCountText, "…")
    assert.equal(projected.region, "board")
    assert.equal(projected.detail, null)
    assert.equal(projected.rules, null)
    assert.equal(projected.glossary, null)
    assert.equal(projected.missing, false)
})

test("boardModel projects a loaded mobile board with filters, detail, rules, and orchestrator state", () => {
    // Arrange
    const state = readyState({
        tasks: [
            task("T-0001", { status: "ready", priority: 1, title: "First" }),
            task("T-0002", { status: "ready", priority: 2, title: "Second", owner: "worker" }),
        ],
        status: {
            paused: true,
            paused_reason: "operator",
            counts: { ready: 1 },
            wip: { load: 1, max_load: 2, mode: "auto" },
            capacity: { reason: "ok" },
            needs_tick: true,
            reasons: ["dirty"],
            plugin_version: "0.8.23",
            engine_version: "0.8.1",
            engine_protocol: 12,
        },
        loop: { session: "ses_child", running: true, parent: "ses_parent", ticks: 4 },
        filter: "worker",
        viewMode: "popup",
        sessionId: "ses_child",
        placement: "mobile",
        detail: {
            id: "T-0001",
            task: task("T-0001", { acceptance: "ok" }),
            history: [],
            loading: false,
            error: "",
        },
        rules: { open: true, rules: [{ id: "R-0001", title: "Rule" }], loading: false, error: "" },
    })

    // Act
    const projected = project(state, 5)

    // Assert
    assert.equal(projected.version, "2:5:touch")
    assert.equal(projected.touchTargets, true)
    assert.equal(projected.compact, true)
    assert.equal(projected.placement, "mobile")
    assert.equal(projected.canAct, true)
    assert.equal(projected.paused, true)
    assert.equal(projected.versionLabel, "plugin 0.8.23 · engine 0.8.1 · protocol 12")
    assert.equal(projected.filterActive, true)
    assert.equal(projected.filterQuery, "worker")
    assert.equal(projected.matchCount, 1)
    assert.equal(projected.filterCountText, "1 match")
    assert.equal(projected.region, "rules")
    assert.equal(projected.orchestrator, "ses_parent")
    assert.equal(projected.orchestratorLabel, "Return to orchestrator")
    assert.equal(projected.hasLoop, true)
    assert.equal(projected.viewLabel, "Side panel")
    assert.equal(projected.tick.includes("paused: operator"), true)
    assert.equal(projected.columns[1]?.empty, false)
    assert.equal(projected.columns[1]?.items.length, 1)
    assert.equal(projected.columns[1]?.items[0]?.id, "T-0002")
    assert.equal(projected.detail?.title, "Task T-0001")
    assert.equal(projected.rules?.rules[0]?.id, "R-0001")
})

test("boardModel projects an open glossary region and prioritizes it over rules", () => {
    // Arrange
    const state = readyState({
        rules: { open: true, rules: [{ id: "R-0001", title: "Rule" }], loading: false, error: "" },
        glossary: {
            open: true,
            terms: [
                { term: "workspace", definition: "Shared root.", aliases: ["working directory"] },
                { term: "agent", definition: "Prompt file.", aliases: ["bot"] },
                { term: "retired", definition: "Old meaning.", status: "archived" },
            ],
            loading: false,
            error: "",
        },
    })

    // Act
    const projected = project(state, 6)

    // Assert
    assert.equal(projected.region, "glossary")
    assert.deepEqual(
        projected.glossary?.terms.map((entry) => ({ term: entry.term, avoid: entry.avoid })),
        [
            { term: "agent", avoid: "avoid: bot" },
            { term: "workspace", avoid: "avoid: working directory" },
        ],
    )
    assert.equal(projected.rules?.rules[0]?.id, "R-0001")
})

test("boardModel hides internal paused reasons in the notice bar", () => {
    // Arrange
    const state = readyState({
        status: {
            paused: true,
            paused_reason: "session ses_abc123 at /Users/dev/project/.fleet/board.sqlite3",
            counts: {},
        },
    })

    // Act
    const projected = project(state, 8)

    // Assert
    assert.equal(projected.paused, true)
    assert.equal(projected.noticeBar?.text, "Ready tasks won't start on their own.")
    assert.equal(projected.noticeBar?.text.includes("ses_"), false)
})

test("boardModel treats an absent glossary state as closed", () => {
    // Arrange
    const state = { ...readyState(), glossary: undefined } as unknown as BoardState

    // Act
    const projected = project(state, 7)

    // Assert
    assert.equal(projected.glossary, null)
    assert.equal(projected.region, "board")
})

test("boardModel projects the restart-in-flight flag", () => {
    // Arrange
    const state = readyState({ restarting: true })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.restarting, true)
    assert.equal(projected.canAct, true)
})

test("boardModel marks an uninitialized board as missing", () => {
    // Arrange
    const state = readyState({ fleetMissing: true, loaded: false })

    // Act
    const projected = model.boardModel(state, 1)

    // Assert
    assert.equal(projected.missing, true)
    assert.equal(projected.canAct, false)
})

test("boardModel projects a side-panel board with empty columns and popup label", () => {
    // Arrange
    const state = readyState({ viewMode: "side", sessionId: "ses_main", loop: null })

    // Act
    const projected = model.boardModel(state, 2)

    // Assert
    assert.equal(projected.viewLabel, "Popup")
    assert.equal(projected.columns[1]?.items.length, 0)
    assert.equal(projected.columns[1]?.empty, true)
})

test("boardModel hides the missing state while loading", () => {
    // Arrange
    const state = readyState({ fleetMissing: true, phase: "loading", loaded: false })

    // Act
    const projected = model.boardModel(state, 3)

    // Assert
    assert.equal(projected.missing, false)
})

test("boardModel labels the orchestrator link for the orchestrator's own session", () => {
    // Arrange
    const state = readyState({
        sessionId: "ses_orchestrator",
        loop: { session: "ses_orchestrator", parent: "ses_outer" },
    })

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.orchestratorLabel, "Return to orchestrator")
})

test("boardModel labels the orchestrator link for another session as open orchestrator", () => {
    // Arrange
    const state = readyState({
        sessionId: "ses_worker",
        loop: { session: "ses_loop", parent: "ses_parent" },
    })

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.orchestrator, "ses_parent")
    assert.equal(projected.orchestratorLabel, "Open orchestrator")
})

test("boardModel supplies defaults for missing tasks, sort, placement, view mode, and detail tasks", () => {
    // Arrange
    const state = {
        ...baseState(),
        version: 1,
        phase: undefined,
        loaded: true,
        tasks: undefined,
        sort: undefined,
        placement: "",
        viewMode: "",
        detail: { id: "T-0001", task: null, history: [], loading: false, error: "" },
    } as unknown as BoardState

    // Act
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.phase, "idle")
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

test("boardModel projects error, notice, busy, and custom loading text without loading columns", () => {
    // Arrange
    const state = readyState({
        phase: "error",
        loaded: false,
        error: "boom",
        notice: "warning",
        busy: true,
        loadingStage: "Loading tasks…",
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.error, "boom")
    assert.equal(projected.notice, "warning")
    assert.equal(projected.busy, true)
    assert.equal(projected.loadingText, "Loading tasks…")
    assert.equal(projected.canAct, false)
    assert.equal(projected.loading, false)
    assert.equal(projected.matchCount, null)
    assert.equal(projected.filterCountText, "—")
    assert.equal(projected.columns[0]?.loading, false)
    assert.equal(projected.columns[0]?.error, true)
    assert.equal(projected.columns[0]?.empty, true)
    assert.equal(projected.columns[0]?.emptyText, "Unavailable")
    assert.equal(projected.columns[0]?.countText, "—")
})

test("boardModel projects the active filter query and match count", () => {
    // Arrange
    const state = readyState({
        tasks: [
            task("T-0001", { status: "ready", title: "Worker task", owner: "worker" }),
            task("T-0002", { status: "ready", title: "Other task" }),
        ],
        filter: " worker ",
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.filterQuery, "worker")
    assert.equal(projected.filterActive, true)
    assert.equal(projected.matchCount, 1)
    assert.equal(projected.filterCountText, "1 match")
    assert.equal(projected.filterSummary, "Search: worker · 1 match")
    assert.equal(projected.columns[1]?.items.length, 1)
})

test("boardModel marks filtered-empty columns with a no-match label", () => {
    // Arrange
    const state = readyState({
        tasks: [task("T-0001", { status: "ready", title: "First" })],
        filter: "missing",
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.matchCount, 0)
    assert.equal(projected.filterCountText, "0 matches")
    assert.equal(projected.columns[1]?.empty, true)
    assert.equal(projected.columns[1]?.emptyText, "No matches")
    assert.equal(projected.columns[1]?.countText, "0")
})

test("boardModel uses the popup-only label for a forced view", () => {
    // Arrange
    const state = {
        ...readyState({ viewMode: "side" }),
        viewForced: true,
    } as unknown as BoardState

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.viewForced, true)
    assert.equal(projected.viewLabel, "Popup only")
})

test("boardModel keeps detail as an overlay while the rules region is active", () => {
    // Arrange
    const state = readyState({
        detail: { id: "T-0001", task: task("T-0001"), history: [], loading: false, error: "" },
        rules: { open: true, rules: [{ id: "R-0001", title: "Rule" }], loading: false, error: "" },
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.region, "rules")
    assert.equal(projected.detail?.id, "T-0001")
    assert.equal(projected.rules?.rules[0]?.id, "R-0001")
})

test("boardModel keeps the board region active while only a detail overlay is open", () => {
    // Arrange
    const state = readyState({
        detail: { id: "T-0001", task: task("T-0001"), history: [], loading: false, error: "" },
        rules: { open: false, rules: [], loading: false, error: "" },
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.region, "board")
    assert.equal(projected.detail?.id, "T-0001")
})

test("boardModel selects the rules region when only rules are open", () => {
    // Arrange
    const state = readyState({
        rules: { open: true, rules: [{ id: "R-0001", title: "Rule" }], loading: false, error: "" },
    })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.region, "rules")
})

test("boardModel projects two whole columns at the reported 623px side-panel width", () => {
    // Arrange
    const state = widthState({ width: 623 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:623")
    assert.deepEqual(projected.layout, { columnWidth: 289, gap: 12, width: 623, visibleColumns: 2 })
    assert.equal(projected.scrollCue, true)
    const available = 623 - 2 * 16
    const wholeColumns = Math.floor((available + 12) / (289 + 12))
    assert.equal(wholeColumns, 2)
    assert.ok(wholeColumns * 289 + (wholeColumns - 1) * 12 <= available)
    assert.equal(projected.columns.length, 7)
})

test("boardModel projects one whole column at the narrow 360px side-panel width", () => {
    // Arrange
    const state = widthState({ width: 360 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:360")
    assert.equal(projected.compact, true)
    assert.deepEqual(projected.layout, { columnWidth: 336, gap: 12, width: 360, visibleColumns: 1 })
    const available = 360 - 2 * 12
    const wholeColumns = Math.floor((available + 12) / (336 + 12))
    assert.equal(wholeColumns, 1)
    assert.ok(wholeColumns * 336 + (wholeColumns - 1) * 12 <= available)
})

test("boardModel keeps compact-width columns just below the compact threshold", () => {
    // Arrange
    const state = widthState({ width: 487 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.compact, true)
    assert.equal(projected.version, "2:3:487")
    assert.deepEqual(projected.layout, { columnWidth: 463, gap: 12, width: 487, visibleColumns: 1 })
})

test("boardModel keeps non-compact columns at the compact threshold", () => {
    // Arrange
    const state = widthState({ width: 521 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.compact, false)
    assert.equal(projected.version, "2:3:521")
    assert.deepEqual(projected.layout, { columnWidth: 489, gap: 12, width: 521, visibleColumns: 1 })
})

test("boardModel fits three whole columns in a wide side panel", () => {
    // Arrange
    const state = widthState({ width: 900 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:900")
    assert.deepEqual(projected.layout, { columnWidth: 281, gap: 12, width: 900, visibleColumns: 3 })
})

test("boardModel fits six whole columns in a very wide side panel", () => {
    // Arrange
    const state = widthState({ width: 2000 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:2000")
    assert.deepEqual(projected.layout, { columnWidth: 318, gap: 12, width: 2000, visibleColumns: 6 })
    assert.equal(projected.scrollCue, true)
})

test("boardModel keeps a positive column width for a tiny panel width", () => {
    // Arrange
    const state = widthState({ width: 20 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:20")
    assert.equal(projected.compact, true)
    assert.deepEqual(projected.layout, { columnWidth: 1, gap: 12, width: 20, visibleColumns: 1 })
})

test("boardModel ignores a non-positive panel width and uses the unknown-width column", () => {
    // Arrange
    const state = widthState({ width: -10 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3")
    assert.deepEqual(projected.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
})

test("boardModel uses the unknown-width column when panel width is absent", () => {
    // Arrange
    const state = widthState()

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3")
    assert.deepEqual(projected.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
    assert.equal(projected.scrollCue, true)
})

test("boardModel fits two whole compact columns for mobile placement with a panel width", () => {
    // Arrange
    const state = widthState({ placement: "mobile", width: 623 })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3:623:touch")
    assert.equal(projected.touchTargets, true)
    assert.equal(projected.compact, true)
    assert.deepEqual(projected.layout, { columnWidth: 293, gap: 12, width: 623, visibleColumns: 2 })
})

test("boardModel uses the unknown-width column for popup placement without a dialog width", () => {
    // Arrange
    const state = widthState({ placement: "popup" })

    // Act
    const projected = boardLayoutModel(state, 3)

    // Assert
    assert.equal(projected.version, "2:3")
    assert.equal(projected.placement, "popup")
    assert.equal(projected.compact, true)
    assert.deepEqual(projected.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
})

const parityTasks = [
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

const paritySharedTasks = parityTasks.map((entry) => ({
    ...entry,
    size: entry.size ?? "",
    created_at: entry.created_at ?? null,
    updated_at: entry.updated_at ?? null,
    completed_at: entry.completed_at ?? null,
    started_at: entry.started_at ?? null,
}))

const sortKeys = ["priority", "created", "updated", "completed", "started", "title", "size"] as const

for (const key of sortKeys) {
    for (const direction of ["asc", "desc"] as const) {
        test(`parity: sortTasks ${key} ${direction} matches the shared ui-model semantics`, () => {
            // Arrange
            const sort = { key, direction }
            const expected = sharedSortTasks(paritySharedTasks, sort).map((entry) => entry.id)

            // Act
            const actual = sortedIds(parityTasks, sort)

            // Assert
            assert.deepEqual(actual, expected)
        })
    }
}

for (const choice of SHARED_SORT_CHOICES) {
    test(`parity: sortKeyLabel ${choice.id} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedSortKeyLabel(choice.id)

        // Act
        const actual = model.sortKeyLabel(choice.id)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const choice of SHARED_SORT_CHOICES) {
    test(`parity: sortKeyShort ${choice.id} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedSortKeyShort(choice.id)

        // Act
        const actual = model.sortKeyShort(choice.id)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const key of sortKeys) {
    test(`parity: defaultDirection ${key} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedDefaultDirection(key)

        // Act
        const actual = model.defaultDirection(key)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const column of ["doing", undefined]) {
    test(`parity: sortChoiceOptions ${column ?? "all"} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedSortChoiceOptions(column)

        // Act
        const actual = model.sortChoiceOptions(column)

        // Assert
        assert.deepEqual(actual, expected)
    })
}

test("parity: sortDirectionOptions matches the shared ui-model semantics", () => {
    // Arrange
    const expected = sharedSortDirectionOptions()

    // Act
    const actual = model.sortDirectionOptions()

    // Assert
    assert.deepEqual(actual, expected)
})

for (const direction of ["asc", "desc"] as const) {
    test(`parity: otherDirection ${direction} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedOtherDirection(direction)

        // Act
        const actual = model.otherDirection(direction)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const direction of ["asc", "desc"] as const) {
    test(`parity: directionGlyph ${direction} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedDirectionGlyph(direction)

        // Act
        const actual = model.directionGlyph(direction)

        // Assert
        assert.equal(actual, expected)
    })
}

test("parity: defaultSortState matches the shared ui-model semantics", () => {
    // Arrange
    const expected = sharedDefaultSortState()

    // Act
    const actual = model.defaultSortState()

    // Assert
    assert.deepEqual(actual, expected)
})

const applyParityCases: ReadonlyArray<{
    name: string
    state: BoardSortState
    choice: string
    direction?: string
}> = [
    { name: "sync default", state: defaultSortFixture(), choice: "default" },
    { name: "sync priority", state: defaultSortFixture(), choice: "priority" },
    { name: "unsynced size", state: { ...defaultSortFixture(), sync: false }, choice: "size" },
]

for (const entry of applyParityCases) {
    test(`parity: applyColumnSort ${entry.name} matches the shared ui-model semantics`, () => {
        // Arrange
        const sharedState = entry.state as unknown as Parameters<typeof sharedApply>[0]
        const expected = sharedApply(sharedState, "ready", entry.choice as never, entry.direction as never)

        // Act
        const actual = model.applyColumnSort(entry.state, "ready", entry.choice, entry.direction)

        // Assert
        assert.deepEqual(actual, expected)
    })
}

for (const sync of [true, false]) {
    test(`parity: flipColumnSort sync ${sync} matches the shared ui-model semantics`, () => {
        // Arrange
        const state = { ...defaultSortFixture(), sync }
        const expected = sharedFlip(state as unknown as Parameters<typeof sharedFlip>[0], "ready")

        // Act
        const actual = model.flipColumnSort(state, "ready")

        // Assert
        assert.deepEqual(actual, expected)
    })
}

for (const state of [defaultSortFixture(), { sync: false, active: undefined, columns: {} } as BoardSortState]) {
    test(`parity: toggleSortSync from sync ${state.sync} and active ${state.active?.key ?? "none"} matches the shared ui-model semantics`, () => {
        // Arrange
        const expected = sharedToggleSortSync(state as unknown as Parameters<typeof sharedToggleSortSync>[0])

        // Act
        const actual = model.toggleSortSync(state)

        // Assert
        assert.deepEqual(actual, expected)
    })
}

test("parity: withColumnSort matches the shared ui-model semantics", () => {
    // Arrange
    const sorts = defaultSortFixture().columns
    const expected = sharedWithColumnSort(sorts as unknown as Parameters<typeof sharedWithColumnSort>[0], "ready", {
        key: "priority",
        direction: "asc",
    })

    // Act
    const actual = model.withColumnSort(sorts, "ready", { key: "priority", direction: "asc" })

    // Assert
    assert.deepEqual(actual, expected)
})

test("parity: toggledColumnSorts matches the shared ui-model semantics", () => {
    // Arrange
    const sorts = defaultSortFixture().columns
    const expected = sharedToggledColumnSorts(
        sorts as unknown as Parameters<typeof sharedToggledColumnSorts>[0],
        "ready",
    )

    // Act
    const actual = model.toggledColumnSorts(sorts, "ready")

    // Assert
    assert.deepEqual(actual, expected)
})

test("parity: columnSort matches the shared ui-model semantics", () => {
    // Arrange
    const sorts = defaultSortFixture().columns
    const expected = sharedColumnSort(sorts as unknown as Parameters<typeof sharedColumnSort>[0], "ready")

    // Act
    const actual = model.columnSort(sorts, "ready")

    // Assert
    assert.deepEqual(actual, expected)
})

type MetadataParityTask = BoardTask & { head_sha?: string }

const metadataParityCases: MetadataParityTask[] = [
    task("T-0001"),
    {
        ...task("T-0001", {
            owner: "worker",
            parent_id: "T-0000",
            lease_until: "2026-01-02T03:04:05Z",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-02T00:00:00Z",
            completed_at: "2026-01-03T00:00:00Z",
            integrated_at: "2026-01-04T00:00:00Z",
            sync_reference: "#24",
            branch: "task/parity",
            touches: ["plugin/gui/view.js", "plugin/src/tui.tsx"],
            attempts: 2,
            delivery: { url: "https://example.test/pr/1", merged: true },
        }),
        head_sha: "abcdef1234567890abcdef",
    },
    {
        ...task("T-0001", {
            owner: "",
            parent_id: "",
            lease_until: "",
            created_at: "",
            updated_at: "",
            completed_at: "",
            integrated_at: "",
            sync_reference: "",
            branch: "",
            touches: [],
            attempts: 0,
        }),
        head_sha: "",
    },
    {
        ...task("T-0001"),
        owner: null,
        parent_id: null,
        lease_until: null,
        created_at: null,
        updated_at: null,
        completed_at: null,
        integrated_at: null,
        sync_reference: null,
        branch: null,
        touches: null,
        attempts: null,
        head_sha: null,
    } as unknown as MetadataParityTask,
]

for (const entry of metadataParityCases) {
    test(`parity: detail metadata for ${entry.id} matches the shared ui-model`, () => {
        // Arrange
        const input = entry as unknown as Parameters<typeof sharedDetailMeta>[0]

        // Act
        const actual = model.detailMetaRows(entry)

        // Assert
        assert.deepEqual(actual, sharedDetailMeta(input))
    })
}

for (const entry of metadataParityCases) {
    test(`parity: detail metadata groups for ${entry.id} match the shared ui-model`, () => {
        // Arrange
        const input = entry as unknown as Parameters<typeof sharedDetailMetaGroups>[0]

        // Act
        const actual = model.detailMetaGroups(entry, entry.id).map((group) => ({
            id: group.id,
            title: group.title,
            rows: group.rows.map((row) => ({
                id: row.id,
                label: row.label,
                value: row.value,
                linkId: row.linkId,
            })),
        }))

        // Assert
        assert.deepEqual(
            actual,
            sharedDetailMetaGroups(input, entry.id).map((group) => ({
                id: group.id,
                title: group.title,
                rows: group.rows.map((row) => ({
                    id: row.id,
                    label: row.label,
                    value: row.value,
                    linkId: row.linkId,
                })),
            })),
        )
    })
}

for (const risk of ["risky", "standard", "trivial", "unknown", undefined]) {
    test(`parity: riskRole ${risk ?? "undefined"} matches the shared risk semantics`, () => {
        // Arrange
        const expected = sharedRiskRole(risk)

        // Act
        const actual = model.riskRole(risk)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const column of ["backlog", "ready", "done", "customlane"]) {
    test(`parity: sortDialogTitle ${column} matches the shared ui-model`, () => {
        // Arrange
        const expected = sharedSortDialogTitle(column)

        // Act
        const actual = model.sortDialogTitle(column)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const sync of [true, false]) {
    test(`parity: sortLinkLabel ${sync} matches the shared ui-model`, () => {
        // Arrange
        const expected = sharedSortLinkLabel(sync)

        // Act
        const actual = model.sortLinkLabel(sync)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const direction of ["asc", "desc"] as const) {
    test(`parity: directionHint ${direction} matches the shared ui-model`, () => {
        // Arrange
        const expected = sharedDirectionHint(direction)

        // Act
        const actual = model.directionHint(direction)

        // Assert
        assert.equal(actual, expected)
    })
}

const deliveryParityCases: Array<{ name: string; input: BoardTask["delivery"] }> = [
    { name: "missing", input: undefined },
    { name: "empty", input: {} },
    {
        name: "full",
        input: {
            url: "https://example.test/pr/1",
            pull_request_number: 7,
            checks_state: "success",
            checks_passing: 2,
            checks_total: 3,
            checks_pending: 1,
            checks_failing: 4,
            review_state: "fleet_approved",
            merged: true,
            stack_parent_id: "T-0000",
            stack_order: 2,
            base_branch: "dev",
        },
    },
    {
        name: "merged timestamp",
        input: { merged_at: "2026-01-02T03:04:05Z", mergeable: "MERGEABLE" } as unknown as BoardTask["delivery"],
    },
    {
        name: "merged without timestamp",
        input: { merged: true, merge_state: "BLOCKED" },
    },
]

for (const entry of deliveryParityCases) {
    test(`parity: deliveryView ${entry.name} matches the shared ui-model`, () => {
        // Arrange
        const expected = sharedDeliveryView(entry.input)

        // Act
        const actual = model.deliveryView(entry.input)

        // Assert
        const canonicalSummary =
            expected && !entry.input?.pull_request_number
                ? `change request · ${expected.summary.split(" · ").slice(1).join(" · ")}`
                : expected?.summary
        assert.deepEqual(actual, expected && { ...expected, summary: canonicalSummary })
    })
}

test("deliverySummary uses canonical change request wording for an empty delivery payload", () => {
    // Arrange
    const empty = {}

    // Act
    const summary = model.deliverySummary(empty)

    // Assert
    assert.equal(summary, "change request · CI 0/0 ? · review ? · merge ?")
})

test("deliverySummary falls back when no delivery payload is present", () => {
    // Arrange
    const missing = undefined

    // Act
    const summary = model.deliverySummary(missing)

    // Assert
    assert.equal(summary, "no delivery")
})

test("deliveryBar clamps widths and handles zero totals", () => {
    // Arrange
    const narrow = { checks_passing: 5, checks_total: 2 }
    const zero = { checks_total: 0 }

    // Act
    const results = [
        model.deliveryBar(narrow, 0),
        model.deliveryBar(zero, 4),
        model.deliveryBar({ checks_total: 2 }, 4),
    ]

    // Assert
    assert.deepEqual(results, ["CI █ 5/2", "CI ░░░░ —", "CI ░░░░ 0/2"])
})

test("parity: task action labels match the shared ui-actions table", () => {
    // Arrange
    const expected = SHARED_TASK_ACTION_LABELS

    // Act
    const actual = model.TASK_ACTION_LABELS

    // Assert
    assert.deepEqual(actual, expected)
})

const actionParityCases: Array<{ name: string; input: BoardTask | undefined }> = [
    { name: "undefined task", input: undefined },
    { name: "archived task", input: task("T-0001", { archived_at: "2026-01-01" }) },
    { name: "backlog task", input: task("T-0001", { status: "backlog" }) },
    { name: "ready task", input: task("T-0001", { status: "ready" }) },
    { name: "doing task", input: task("T-0001", { status: "doing" }) },
    { name: "review task", input: task("T-0001", { status: "review" }) },
    { name: "blocked task", input: task("T-0001", { status: "blocked" }) },
    { name: "done unmerged delivery", input: task("T-0001", { status: "done", delivery: {} }) },
    { name: "cancelled merged delivery", input: task("T-0001", { status: "cancelled", delivery: { merged: true } }) },
]

for (const entry of actionParityCases) {
    test(`parity: available task actions for ${entry.name} matches ui-actions`, () => {
        // Arrange
        const input = entry.input

        // Act
        const actual = model.availableTaskActions(input)

        // Assert
        assert.deepEqual(
            actual,
            sharedAvailableTaskActions(input as unknown as Parameters<typeof sharedAvailableTaskActions>[0]),
        )
    })
}

const restartToastCases: Array<{ name: string; reply: LoopRestartReply }> = [
    { name: "restarted reports public copy", reply: { ok: true, action: "restarted", session: "ses_new" } },
    { name: "restarted without a session reports public copy", reply: { ok: true, action: "restarted" } },
    {
        name: "restarted retirement failure reports public manual-retirement copy",
        reply: {
            ok: true,
            action: "restarted",
            session: "ses_new",
            retirement_failed: true,
            next_step: "Retire the old session manually.",
        },
    },
    {
        name: "restarted retirement failure without a next step reports public manual-retirement copy",
        reply: { ok: true, action: "restarted", session: "ses_new", retirement_failed: true },
    },
    {
        name: "restarted with a next step reports public copy without the next step",
        reply: { ok: true, action: "restarted", session: "ses_new", next_step: "Run a tick." },
    },
    {
        name: "already_replaced reports public copy without the session",
        reply: { ok: true, action: "already_replaced", session: "ses_live" },
    },
    { name: "already_replaced without a session reports public copy", reply: { action: "already_replaced" } },
    {
        name: "busy reports public recovery copy without the next step",
        reply: { action: "busy", next_step: "Wait for the tick." },
    },
    { name: "busy without a next step reports public recovery copy", reply: { action: "busy" } },
    {
        name: "no_session reports public recovery copy without the next step",
        reply: { action: "no_session", next_step: "Run a tick first." },
    },
    { name: "no_session without a next step reports public recovery copy", reply: { action: "no_session" } },
    {
        name: "failed reports public failure copy without the error or next step",
        reply: { action: "failed", error: "engine refused", next_step: "Check the log." },
    },
    { name: "failed without an error reports public failure copy", reply: { action: "failed" } },
    {
        name: "config-error reports public configuration recovery copy",
        reply: { action: "config-error", error: "invalid loop model" },
    },
    { name: "unknown action reports public failure copy", reply: { action: "mystery" } },
    { name: "empty reply reports public failure copy", reply: {} },
]

for (const entry of restartToastCases) {
    test(`loopRestartToast maps ${entry.name} and matches the shared contract`, () => {
        // Arrange
        const reply = entry.reply

        // Act
        const actual = model.loopRestartToast(reply)

        // Assert
        assert.deepEqual(actual, sharedLoopRestartToast(reply))
    })
}

test("loopRestartToast treats a missing reply as an unknown restart failure", () => {
    // Arrange
    const reply = null

    // Act
    const actual = model.loopRestartToast(reply)

    // Assert
    assert.deepEqual(actual, {
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
})

test("formatWhen formats timestamps and placeholders", () => {
    // Arrange
    const inputs: Array<string | undefined> = ["2026-01-02T03:04:05Z", undefined]

    // Act
    const actual = inputs.map((input) => model.formatWhen(input))

    // Assert
    assert.deepEqual(actual, ["2026-01-02 03:04:05", "—"])
})

const sizeCases: Array<{ bytes: number; expected: string }> = [
    { bytes: 512, expected: "512 B" },
    { bytes: 2048, expected: "2.0 KiB" },
    { bytes: 2 * 1024 * 1024, expected: "2.0 MiB" },
]

for (const entry of sizeCases) {
    test(`attachmentSize formats ${entry.bytes} bytes`, () => {
        // Arrange
        const bytes = entry.bytes

        // Act
        const actual = model.attachmentSize(bytes)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedAttachmentSize(bytes))
    })
}

test("attachmentRows matches the shared ui-model output", () => {
    // Arrange
    const attachments = fullDetailTask.attachments ?? []

    // Act
    const actual = model.attachmentRows(attachments)

    // Assert
    assert.deepEqual(actual, sharedAttachmentRows(attachments as unknown as Parameters<typeof sharedAttachmentRows>[0]))
})

test("detailModel gives an invisible-only risk the neutral tone", () => {
    // Arrange
    const invisibleRisk = task("T-0001", { risk: "\u200b\u200d" })
    const detail = { id: "T-0001", task: invisibleRisk, history: [], loading: false, error: "" }

    // Act
    const actual = model.detailModel(detail, [invisibleRisk])

    // Assert
    assert.equal((actual as unknown as { riskTone: string }).riskTone, "text-weak")
})

test("detailModel colors a risk wrapped in invisible characters like its visible value", () => {
    // Arrange
    const invisibleRisk = task("T-0001", { risk: "\u200brisky\u200d" })
    const detail = { id: "T-0001", task: invisibleRisk, history: [], loading: false, error: "" }

    // Act
    const actual = model.detailModel(detail, [invisibleRisk])

    // Assert
    assert.equal((actual as unknown as { riskColor: string }).riskColor, "var(--status-danger)")
})

test("detailModel projects attachment controls and counts", () => {
    // Arrange
    const detail = {
        id: "T-0001",
        task: fullDetailTask,
        history: [],
        loading: false,
        error: "",
    }

    // Act
    const actual = model.detailModel(detail, [fullDetailTask])

    // Assert
    assert.deepEqual(actual?.attachments, [
        {
            id: "att1",
            displayName: "notes.txt",
            mediaType: "text/plain",
            sizeLabel: "2.0 KiB",
            storagePath: ".fleet/attachments/notes.txt",
            sha256: "abc",
            byteSize: 2048,
        },
    ])
})

const parseTagCases: Array<{ name: string; value: string; expected: string[] }> = [
    { name: "empty input", value: "", expected: [] },
    { name: "whitespace and comma separators", value: "#GUI, bug  core\n#gui", expected: ["gui", "bug", "core"] },
    { name: "hash-only tokens are dropped", value: "#, ## ", expected: [] },
    { name: "mixed separators dedupe preserving order", value: "  a,b, C ,a ", expected: ["a", "b", "c"] },
]

for (const entry of parseTagCases) {
    test(`parseTagInput parity: ${entry.name}`, () => {
        // Arrange
        const value = entry.value

        // Act
        const actual = model.parseTagInput(value)

        // Assert
        assert.deepEqual(actual, entry.expected)
        assert.deepEqual(actual, sharedParseTagInput(value))
    })
}

const tagMatchCases: Array<{ name: string; task: BoardTask; wanted: string[]; expected: boolean }> = [
    { name: "empty wanted matches untagged", task: task("T-0001"), wanted: [], expected: true },
    {
        name: "no wanted matches all tags",
        task: task("T-0001", { tags: ["gui", "bug"] }),
        wanted: ["gui"],
        expected: true,
    },
    {
        name: "is case-insensitive on task and wanted",
        task: task("T-0001", { tags: ["Gui"] }),
        wanted: ["gUi"],
        expected: true,
    },
    {
        name: "requires every wanted tag",
        task: task("T-0001", { tags: ["gui", "bug"] }),
        wanted: ["gui", "docs"],
        expected: false,
    },
    { name: "missing task tags do not match", task: task("T-0001"), wanted: ["gui"], expected: false },
]

for (const entry of tagMatchCases) {
    test(`tagsMatch parity: ${entry.name}`, () => {
        // Arrange
        const input = entry.task
        const wanted = entry.wanted

        // Act
        const actual = model.tagsMatch(input, wanted)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedTagsMatch(input, wanted))
    })
}

const taskTagsCases: Array<{ name: string; input: BoardTask; expected: string[] }> = [
    { name: "tagged task", input: task("T-0001", { tags: ["gui", "bug"] }), expected: ["gui", "bug"] },
    { name: "untagged task", input: task("T-0002"), expected: [] },
]

for (const entry of taskTagsCases) {
    test(`taskTags parity: ${entry.name}`, () => {
        // Arrange
        const input = entry.input

        // Act
        const actual = model.taskTags(input)

        // Assert
        assert.deepEqual(actual, entry.expected)
        assert.deepEqual(actual, sharedTaskTags(input))
    })
}

const effectiveTagCases: Array<{ name: string; filters: TagFilters | undefined; column: string; expected: string[] }> =
    [
        { name: "undefined filters", filters: undefined, column: "ready", expected: [] },
        { name: "board tags only", filters: { board: ["gui"], lanes: {} }, column: "ready", expected: ["gui"] },
        {
            name: "column tags only",
            filters: { board: [], lanes: { ready: ["core"] } },
            column: "ready",
            expected: ["core"],
        },
        {
            name: "board then column tags",
            filters: { board: ["gui"], lanes: { ready: ["core", "bug"] } },
            column: "ready",
            expected: ["gui", "core", "bug"],
        },
        {
            name: "other column tags do not leak",
            filters: { board: ["gui"], lanes: { doing: ["other"] } },
            column: "ready",
            expected: ["gui"],
        },
    ]

for (const entry of effectiveTagCases) {
    test(`effectiveTags parity: ${entry.name}`, () => {
        // Arrange
        const filters = entry.filters
        const column = entry.column

        // Act
        const actual = model.effectiveTags(filters, column)

        // Assert
        assert.deepEqual(actual, entry.expected)
        assert.deepEqual(actual, sharedEffectiveTags(filters, column as Parameters<typeof sharedEffectiveTags>[1]))
    })
}

const withLaneTagsCases: Array<{
    name: string
    original: TagFilters
    column: string
    tags: string[]
    expected: TagFilters
}> = [
    {
        name: "adds tags to an untouched lane",
        original: { board: ["gui"], lanes: { doing: ["other"] } },
        column: "ready",
        tags: ["core"],
        expected: { board: ["gui"], lanes: { doing: ["other"], ready: ["core"] } },
    },
    {
        name: "replaces tags on a filtered lane",
        original: { board: ["gui"], lanes: { ready: ["core"], doing: ["other"] } },
        column: "ready",
        tags: ["bug"],
        expected: { board: ["gui"], lanes: { ready: ["bug"], doing: ["other"] } },
    },
    {
        name: "deletes a lane when tags are empty",
        original: { board: ["gui"], lanes: { ready: ["bug"], doing: ["other"] } },
        column: "ready",
        tags: [],
        expected: { board: ["gui"], lanes: { doing: ["other"] } },
    },
]

for (const entry of withLaneTagsCases) {
    test(`withLaneTags: ${entry.name}`, () => {
        // Arrange
        const original = entry.original
        const snapshot = structuredClone(original)

        // Act
        const actual = model.withLaneTags(original, entry.column, entry.tags)

        // Assert
        assert.deepEqual(actual, entry.expected)
        assert.deepEqual(original, snapshot)
        assert.deepEqual(
            sharedWithLaneTags(original, entry.column as Parameters<typeof sharedWithLaneTags>[1], entry.tags),
            actual,
        )
    })
}

const chipCases: Array<{ name: string; tags: string[]; width: number; expected: string }> = [
    { name: "no tags", tags: [], width: 32, expected: "" },
    { name: "one chip", tags: ["core"], width: 32, expected: "#core" },
    { name: "all chips fit", tags: ["alpha", "beta"], width: 32, expected: "#alpha #beta" },
    {
        name: "overflow collapses the rest into a count",
        tags: ["alpha", "beta", "gamma"],
        width: 10,
        expected: "#alpha +2",
    },
    {
        name: "first long chip truncates",
        tags: ["supercalifragilistic"],
        width: 8,
        expected: "#superc…",
    },
    {
        name: "truncated first chip keeps the remaining count",
        tags: ["superlong", "next"],
        width: 8,
        expected: "#sup… +1",
    },
    { name: "wide characters fit with a count suffix", tags: ["界面", "core"], width: 8, expected: "#界面 +1" },
    { name: "wide characters overflow with a count", tags: ["界面", "core"], width: 7, expected: "#界… +1" },
]

for (const entry of chipCases) {
    test(`tagChipLine parity: ${entry.name}`, () => {
        // Arrange
        const tags = entry.tags
        const width = entry.width

        // Act
        const actual = model.tagChipLine(tags, width)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedTagChipLine(tags, width))
    })
}

test("tagChipLine matches the shared TUI formatting for overflowing tags", () => {
    // Arrange
    const tags = ["alpha", "beta", "gamma", "delta", "epsilon"]
    const width = 32

    // Act
    const actual = model.tagChipLine(tags, width)

    // Assert
    assert.equal(actual, sharedTagChipLine(tags, width))
    assert.match(actual, / \+[0-9]+$/)
})

test("tagFilterLabel matches the shared TUI formatting for long board tags", () => {
    // Arrange
    const filters: TagFilters = { board: ["alpha", "beta", "gamma", "delta"], lanes: {} }

    // Act
    const actual = model.tagFilterLabel(filters)

    // Assert
    assert.equal(actual, sharedTagFilterLabel(filters))
    assert.match(actual, /^: #alpha/)
})

const filterLabelCases: Array<{ name: string; filters: TagFilters; expected: string }> = [
    { name: "no board tags", filters: { board: [], lanes: { ready: ["core"] } }, expected: "" },
    { name: "one board tag", filters: { board: ["gui"], lanes: {} }, expected: ": #gui" },
    {
        name: "long board tags truncate",
        filters: { board: ["alpha", "beta", "gamma", "delta"], lanes: {} },
        expected: sharedTagFilterLabel({ board: ["alpha", "beta", "gamma", "delta"] }),
    },
]

for (const entry of filterLabelCases) {
    test(`tagFilterLabel parity: ${entry.name}`, () => {
        // Arrange
        const filters = entry.filters

        // Act
        const actual = model.tagFilterLabel(filters)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedTagFilterLabel(filters))
    })
}

const boardTagButtonLabelCases: Array<{ name: string; filters: TagFilters; expected: string }> = [
    { name: "no board tags", filters: { board: [], lanes: {} }, expected: "Tags" },
    { name: "one board tag", filters: { board: ["gui"], lanes: {} }, expected: "Tags: #gui" },
    {
        name: "long board tags truncate",
        filters: { board: ["alpha", "beta", "gamma", "delta"], lanes: {} },
        expected: `Tags${sharedTagFilterLabel({ board: ["alpha", "beta", "gamma", "delta"] })}`,
    },
]

for (const entry of boardTagButtonLabelCases) {
    test(`boardTagButtonLabel: ${entry.name}`, () => {
        // Arrange
        const filters = entry.filters

        // Act
        const actual = model.boardTagButtonLabel(filters)

        // Assert
        assert.equal(actual, entry.expected)
    })
}

const widthCases: Array<{ name: string; value: string; expected: number }> = [
    { name: "empty", value: "", expected: 0 },
    { name: "ascii", value: "abc", expected: 3 },
    { name: "wide characters", value: "界面", expected: 4 },
    { name: "gap character is one column", value: "\u2000", expected: 1 },
    { name: "combining mark is zero width", value: "e\u0301", expected: 1 },
    { name: "format mark is zero width", value: "a\u200db", expected: 2 },
]

for (const entry of widthCases) {
    test(`displayWidth parity: ${entry.name}`, () => {
        // Arrange
        const value = entry.value

        // Act
        const actual = model.displayWidth(value)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedDisplayWidth(value))
    })
}

const truncateCases: Array<{ name: string; value: string; width: number; expected: string }> = [
    { name: "short value fits", value: "abc", width: 5, expected: "abc" },
    { name: "non-finite width behaves like one column", value: "abc", width: Number.NaN, expected: "…" },
    { name: "zero width behaves like one column", value: "abc", width: 0, expected: "…" },
    { name: "truncates ascii", value: "abcdef", width: 4, expected: "abc…" },
    { name: "keeps wide boundaries", value: "界面", width: 3, expected: "界…" },
    { name: "empty when first wide char cannot fit", value: "界面", width: 2, expected: "…" },
    { name: "trims trailing zero-width marks", value: "ab\u0301cd", width: 3, expected: "ab…" },
    { name: "single-column width", value: "界", width: 1, expected: "…" },
]

for (const entry of truncateCases) {
    test(`truncate parity: ${entry.name}`, () => {
        // Arrange
        const value = entry.value
        const width = entry.width

        // Act
        const actual = model.truncate(value, width)

        // Assert
        assert.equal(actual, entry.expected)
        assert.equal(actual, sharedTruncate(value, width))
    })
}

const columnTasksForTagCases: Array<{ name: string; column: string; expected: string[] }> = [
    {
        name: "ready column applies search and board and column tags",
        column: "ready",
        expected: ["T-0001"],
    },
    {
        name: "doing column applies board tags without another column's tags",
        column: "doing",
        expected: ["T-0004"],
    },
]

for (const entry of columnTasksForTagCases) {
    test(`columnTasksFor tag projection: ${entry.name}`, () => {
        // Arrange
        const tasks = [
            task("T-0001", { status: "ready", title: "Alpha", tags: ["gui", "bug"] }),
            task("T-0002", { status: "ready", title: "Alpha", tags: ["gui"] }),
            task("T-0003", { status: "ready", title: "Beta", tags: ["gui", "bug"] }),
            task("T-0004", { status: "doing", title: "Alpha", tags: ["gui"] }),
        ]
        const filters: TagFilters = { board: ["GUI"], lanes: { ready: ["bug"] } }

        // Act
        const actual = model.columnTasksFor(tasks, entry.column, "alpha", filters)

        // Assert
        assert.deepEqual(
            actual.map((item) => item.id),
            entry.expected,
        )
    })
}

test("boardModel applies search AND board tag filters AND column tag filters", () => {
    // Arrange
    const tasks = [
        task("T-0001", { status: "ready", title: "Alpha", tags: ["gui", "bug"] }),
        task("T-0002", { status: "ready", title: "Alpha", tags: ["gui"] }),
        task("T-0003", { status: "ready", title: "Beta", tags: ["gui", "bug"] }),
        task("T-0004", { status: "doing", title: "Alpha", tags: ["gui"] }),
    ]
    const state = readyState({
        tasks,
        filter: "alpha",
        tagFilters: { board: ["GUI"], lanes: { ready: ["bug"] } },
    })

    // Act
    const projected = model.boardModel(state, 1)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    const doing = projected.columns.find((column) => column.id === "doing")
    assert.deepEqual(
        ready?.items.map((entry) => entry.id),
        ["T-0001"],
    )
    assert.deepEqual(
        doing?.items.map((entry) => entry.id),
        ["T-0004"],
    )
    assert.equal(ready?.items[0]?.tagLine, "#gui #bug")
    assert.equal(projected.showTagControls, true)
    assert.equal(projected.boardTagLabel, "Tags: #GUI")
    assert.equal(ready?.tagLabel, "#1")
    assert.equal(projected.filterButtonLabel, "Filter 2")
})

test("boardModel keeps tagged cards aside from untagged cards and collapses long tag lists", () => {
    // Arrange
    const longTags = [
        "alpha",
        "coordination",
        "desktop",
        "display",
        "filtering",
        "gui",
        "keyboard",
        "layout",
        "mobile",
        "narrow",
    ]
    const state = readyState({
        tasks: [
            task("T-0001", { status: "ready", tags: longTags }),
            task("T-0002", { status: "ready", title: "Untagged" }),
        ],
    })

    // Act
    const projected = model.boardModel(state, 1)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    const taggedCard = ready?.items.find((item) => item.id === "T-0001")
    const untaggedCard = ready?.items.find((item) => item.id === "T-0002")
    assert.equal(taggedCard?.tagLine, sharedTagChipLine(longTags, 32))
    assert.match(taggedCard?.tagLine ?? "", / \+[0-9]+$/)
    assert.equal(untaggedCard?.tagLine, "")
})

test("boardModel reports an empty column when tag filters exclude its tasks", () => {
    // Arrange
    const state = readyState({
        tasks: [task("T-0001", { status: "ready", tags: ["gui"] })],
        tagFilters: { board: ["missing"], lanes: {} },
    })

    // Act
    const projected = project(state, 1)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    assert.deepEqual(ready?.items, [])
    assert.equal(ready?.countText, "0")
    assert.equal(ready?.empty, true)
    assert.equal(ready?.emptyText, "No matches")
    assert.equal(projected.matchCount, 0)
    assert.equal(projected.filterActive, true)
    assert.equal(projected.tagFilterActive, true)
    assert.equal(projected.noMatch, true)
})

test("boardModel leaves input tasks and tag filters unchanged", () => {
    // Arrange
    const tasks = [
        task("T-0001", { status: "ready", tags: ["gui", "bug"] }),
        task("T-0002", { status: "ready", tags: ["gui"] }),
    ]
    const tagFilters: TagFilters = { board: ["gui"], lanes: { ready: ["bug"] } }
    const state = readyState({ tasks, tagFilters })
    const tasksBefore = structuredClone(tasks)
    const filtersBefore = structuredClone(tagFilters)

    // Act
    const projected = model.boardModel(state, 1)

    // Assert
    assert.deepEqual(state.tasks, tasksBefore)
    assert.deepEqual(state.tagFilters, filtersBefore)
    assert.notEqual(state.tasks, projected.columns.find((column) => column.id === "ready")?.items)
})

const tagControlCases: Array<{ name: string; state: BoardState; expected: boolean }> = [
    { name: "untagged without filters", state: readyState({ tasks: [task("T-0001")] }), expected: false },
    {
        name: "tagged task without filters",
        state: readyState({ tasks: [task("T-0001", { tags: ["gui"] })] }),
        expected: true,
    },
    {
        name: "untagged with board filter",
        state: readyState({
            tasks: [task("T-0001")],
            tagFilters: { board: ["gui"], lanes: {} },
        }),
        expected: true,
    },
    {
        name: "untagged with column filter",
        state: readyState({
            tasks: [task("T-0001")],
            tagFilters: { board: [], lanes: { ready: ["gui"] } },
        }),
        expected: true,
    },
    {
        name: "empty column lane does not show controls",
        state: readyState({
            tasks: [task("T-0001")],
            tagFilters: { board: [], lanes: { ready: [] } },
        }),
        expected: false,
    },
    {
        name: "undefined column lane does not show controls",
        state: readyState({
            tasks: [task("T-0001")],
            tagFilters: { board: [], lanes: { ready: undefined } },
        }),
        expected: false,
    },
]

for (const entry of tagControlCases) {
    test(`boardModel tag controls visibility: ${entry.name}`, () => {
        // Arrange
        const state = entry.state

        // Act
        const projected = model.boardModel(state, 1)

        // Assert
        assert.equal(projected.showTagControls, entry.expected)
    })
}

const columnTagButtonLabelCases: Array<{ name: string; filters: TagFilters; column: string; expected: string }> = [
    {
        name: "counts tags on a filtered column",
        filters: { board: ["gui"], lanes: { ready: ["core"] } },
        column: "ready",
        expected: "#1",
    },
    {
        name: "uses a bare marker on an unfiltered column",
        filters: { board: ["gui"], lanes: { ready: ["core"] } },
        column: "doing",
        expected: "#",
    },
]

for (const entry of columnTagButtonLabelCases) {
    test(`columnTagButtonLabel: ${entry.name}`, () => {
        // Arrange
        const filters = entry.filters

        // Act
        const actual = model.columnTagButtonLabel(filters, entry.column)

        // Assert
        assert.equal(actual, entry.expected)
    })
}

test("withBoardTagInput replaces board tags and keeps column tags", () => {
    // Arrange
    const filters: TagFilters = { board: ["gui"], lanes: { ready: ["core"] } }

    // Act
    const actual = model.withBoardTagInput(filters, "#bug, docs")

    // Assert
    assert.deepEqual(actual, { board: ["bug", "docs"], lanes: { ready: ["core"] } })
})

test("withColumnTagInput sets one column's tags and keeps board and other columns", () => {
    // Arrange
    const filters: TagFilters = { board: ["gui"], lanes: { ready: ["core"] } }

    // Act
    const actual = model.withColumnTagInput(filters, "doing", "ops")

    // Assert
    assert.deepEqual(actual, { board: ["gui"], lanes: { ready: ["core"], doing: ["ops"] } })
})

test("CARD_TAG_WIDTH is the chip line width", () => {
    // Arrange
    const expected = 32

    // Act
    const actual = model.CARD_TAG_WIDTH

    // Assert
    assert.equal(actual, expected)
})

test("cardModel exposes changeRequest and omits duplicate dependency and change-request flags", () => {
    // Arrange
    const input = task("T-0001", {
        owner: "worker",
        deps: ["T-0000"],
        delivery: { pull_request_number: 42, checks_state: "success", review_state: "fleet_approved" },
    })

    // Act
    const actual = model.cardModel(input)

    // Assert
    assert.equal(actual.changeRequest, "#42")
    assert.equal(actual.deps, "1 dep")
    assert.equal(actual.flags, "worker · CI success · review approved")
    assert.equal("pr" in actual, false)
})

test("detailModel exposes changeRequest instead of a pr field", () => {
    // Arrange
    const taskWithDelivery = task("T-0001", {
        delivery: { pull_request_number: 42, checks_state: "success", review_state: "fleet_approved" },
    })

    // Act
    const projected = model.detailModel(
        { id: "T-0001", task: taskWithDelivery, history: [], loading: false, error: "" },
        [taskWithDelivery],
    )

    // Assert
    assert.equal(projected?.changeRequest, "#42")
    assert.equal("pr" in (projected ?? {}), false)
})

test("boardModel includes per-lane tags in filter detail and keeps filtered lanes visible", () => {
    // Arrange
    const state = readyState({
        tasks: [
            task("T-0001", { status: "ready", tags: ["core"] }),
            task("T-0002", { status: "doing", tags: ["bug"] }),
        ],
        tagFilters: { board: ["core"], lanes: { doing: ["bug"] } },
    })

    // Act
    const projected = project(state, 1)

    // Assert
    assert.equal(projected.filterDetail, "Tags: #core · In progress: #bug")
    assert.equal(projected.listColumns?.map((column) => column.id).join(","), "ready,doing")
    assert.equal(projected.listColumns?.find((column) => column.id === "doing")?.emptyText, "No matches")
    assert.equal(projected.listColumns?.find((column) => column.id === "doing")?.collapsed, false)
})

test("taskOrder limits adjacent task navigation to the selected lane", () => {
    // Arrange
    const state = {
        tasks: [
            task("T-0001", { status: "ready" }),
            task("T-0002", { status: "doing" }),
            task("T-0003", { status: "ready" }),
        ],
        lane: "ready",
    }

    // Act
    const order = model.taskOrder(state)

    // Assert
    assert.deepEqual(order, ["T-0001", "T-0003"])
})

test("boardModel detail navigation follows the selected lane", () => {
    // Arrange
    const readyTask = task("T-0001", { status: "ready" })
    const doingTask = task("T-0002", { status: "doing" })
    const state = readyState({
        tasks: [readyTask, doingTask],
        lane: "ready",
        detail: { id: "T-0001", task: readyTask, history: [], loading: false, error: "" },
    })

    // Act
    const projected = project(state, 1)

    // Assert
    assert.equal(projected.detail?.canNext, false)
    assert.equal(projected.detail?.nextId, "")
})

test("cardModel projects a collapsed tag line for a tagged task", () => {
    // Arrange
    const input = task("T-0001", { tags: ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta"] })

    // Act
    const actual = model.cardModel(input).tagLine

    // Assert
    assert.match(actual, /^#alpha /)
    assert.match(actual, / \+[0-9]+$/)
})

test("cardModel projects an empty tag line for an untagged task", () => {
    // Arrange
    const input = task("T-0002")

    // Act
    const actual = model.cardModel(input).tagLine

    // Assert
    assert.equal(actual, "")
})

test("cardTagLine matches the shared chip line for a tagged task", () => {
    // Arrange
    const tags = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta"]
    const input = task("T-0001", { tags })

    // Act
    const actual = model.cardTagLine(input)

    // Assert
    assert.equal(actual, sharedTagChipLine(tags, 32))
})

unitCases<string, string>("statusLabel", (status: string) => model.statusLabel(status), [
    { name: "falls back to the visible custom status", input: "custom", expected: "custom" },
    { name: "uses an em dash for a blank status", input: "", expected: "—" },
])

unitCases<string, string>("statusGlyph", (status: string) => model.statusGlyph(status), [
    { name: "uses the default glyph for an unknown status", input: "custom", expected: "○" },
])

unitCases<BoardTask, string | undefined>("cardModel", (input: BoardTask) => model.cardModel(input).status, [
    {
        name: "defaults a missing status to an empty string",
        input: { id: "T-0001", title: "No status" } as never,
        expected: "",
    },
    {
        name: "preserves a custom status",
        input: task("T-0009", { status: "custom", title: "Custom" }),
        expected: "custom",
    },
])

type NextAction = { title: string; detail: string; actionLabel: string } | null

unitCases<BoardTask | null, NextAction>(
    "detailNextAction",
    (input: BoardTask | null) => model.detailNextAction(input),
    [
        { name: "returns null for a missing task", input: null, expected: null },
        {
            name: "describes backlog tasks",
            input: task("T-0001", { status: "backlog" }),
            expected: {
                title: "Backlog",
                detail: "Move this task to ready when work can begin.",
                actionLabel: "Task actions",
            },
        },
        {
            name: "describes ready tasks",
            input: task("T-0001", { status: "ready" }),
            expected: {
                title: "Ready to start",
                detail: "Claim this task to begin work.",
                actionLabel: "Task actions",
            },
        },
        {
            name: "names the owner of a doing task",
            input: task("T-0001", { status: "doing", owner: "worker" }),
            expected: { title: "Work in progress", detail: "Owned by worker.", actionLabel: "Task actions" },
        },
        {
            name: "notes a doing task without an owner",
            input: task("T-0001", { status: "doing" }),
            expected: { title: "Work in progress", detail: "No owner assigned.", actionLabel: "Task actions" },
        },
        {
            name: "asks for verification before review when required",
            input: task("T-0001", { status: "review", verify_required: true, verified: false }),
            expected: {
                title: "Awaiting review",
                detail: "Complete verification, then record a review or finish.",
                actionLabel: "Task actions",
            },
        },
        {
            name: "describes review without verification",
            input: task("T-0001", { status: "review", verify_required: false }),
            expected: {
                title: "Awaiting review",
                detail: "Record a review or finish when approved.",
                actionLabel: "Task actions",
            },
        },
        {
            name: "shows a blocked reason",
            input: task("T-0001", { status: "blocked", blocked_reason: "waiting" }),
            expected: { title: "Blocked", detail: "waiting", actionLabel: "Task actions" },
        },
        {
            name: "falls back for a blocked task without a reason",
            input: task("T-0001", { status: "blocked" }),
            expected: {
                title: "Blocked",
                detail: "Resolve the blocker to continue.",
                actionLabel: "Task actions",
            },
        },
        {
            name: "describes done tasks",
            input: task("T-0001", { status: "done" }),
            expected: { title: "Done", detail: "No further action needed.", actionLabel: "Task actions" },
        },
        {
            name: "shows a cancellation reason",
            input: task("T-0001", { status: "cancelled", blocked_reason: "obsolete" }),
            expected: { title: "Cancelled", detail: "obsolete", actionLabel: "Task actions" },
        },
        {
            name: "falls back for a cancelled task without a reason",
            input: task("T-0001", { status: "cancelled" }),
            expected: { title: "Cancelled", detail: "This task is cancelled.", actionLabel: "Task actions" },
        },
        {
            name: "falls back for an unknown status",
            input: task("T-0001", { status: "custom" }),
            expected: {
                title: "Next step",
                detail: "Open Task actions to continue.",
                actionLabel: "Task actions",
            },
        },
    ],
)

type StageEntry = { value: string; tone: string }

function stageSnapshot(stages: ReturnType<BoardModelModule["taskStages"]>): Record<string, StageEntry> {
    return Object.fromEntries(stages.map((stage) => [stage.id, { value: stage.value, tone: stage.tone }]))
}

unitCases<BoardTask | null, Record<string, StageEntry>>(
    "taskStages",
    (input: BoardTask | null) => stageSnapshot(model.taskStages(input)),
    [
        {
            name: "uses em dashes for a missing task",
            input: null,
            expected: {
                work: { value: "—", tone: "" },
                ci: { value: "—", tone: "" },
                review: { value: "—", tone: "" },
                merge: { value: "—", tone: "" },
            },
        },
        {
            name: "marks failing checks, blocked review, and conflicting merge",
            input: task("T-0001", {
                status: "doing",
                delivery: {
                    checks_state: "failure",
                    review_state: "fleet_blocked",
                    mergeable: "CONFLICTING",
                },
            }),
            expected: {
                work: { value: "In progress", tone: "run" },
                ci: { value: "0/0 failure", tone: "bad" },
                review: { value: "blocked", tone: "bad" },
                merge: { value: "CONFLICTING", tone: "bad" },
            },
        },
        {
            name: "marks pending checks, pending review, and dirty merge",
            input: task("T-0002", {
                status: "done",
                delivery: { checks_state: "pending", review_state: "pending", merge_state: "DIRTY" },
            }),
            expected: {
                work: { value: "Done", tone: "ok" },
                ci: { value: "0/0 pending", tone: "run" },
                review: { value: "pending", tone: "rev" },
                merge: { value: "DIRTY", tone: "bad" },
            },
        },
        {
            name: "marks clean checks, approved review, and mergeable delivery",
            input: task("T-0003", {
                status: "done",
                delivery: { checks_state: "success", review_state: "fleet_approved", mergeable: "MERGEABLE" },
            }),
            expected: {
                work: { value: "Done", tone: "ok" },
                ci: { value: "0/0 success", tone: "ok" },
                review: { value: "approved", tone: "ok" },
                merge: { value: "MERGEABLE", tone: "ok" },
            },
        },
        {
            name: "leaves absent delivery states neutral and unknown merge in review",
            input: task("T-0004", {
                status: "ready",
                delivery: { checks_state: "none", mergeable: "UNKNOWN" },
            }),
            expected: {
                work: { value: "Ready", tone: "" },
                ci: { value: "0/0 none", tone: "" },
                review: { value: "—", tone: "" },
                merge: { value: "UNKNOWN", tone: "rev" },
            },
        },
        {
            name: "treats a blocked merge state as blocked even when mergeable",
            input: task("T-0005", {
                status: "review",
                delivery: { mergeable: "MERGEABLE", merge_state: "BLOCKED" },
            }),
            expected: {
                work: { value: "Review", tone: "" },
                ci: { value: "0/0 ?", tone: "" },
                review: { value: "—", tone: "rev" },
                merge: { value: "MERGEABLE", tone: "bad" },
            },
        },
        {
            name: "treats an unstable merge state as blocked",
            input: task("T-0006", {
                status: "review",
                delivery: { merge_state: "UNSTABLE" },
            }),
            expected: {
                work: { value: "Review", tone: "" },
                ci: { value: "0/0 ?", tone: "" },
                review: { value: "—", tone: "rev" },
                merge: { value: "UNSTABLE", tone: "bad" },
            },
        },
        {
            name: "marks merged delivery complete despite a blocked merge state",
            input: task("T-0007", {
                status: "done",
                delivery: { merged: true, merge_state: "BLOCKED" },
            }),
            expected: {
                work: { value: "Done", tone: "ok" },
                ci: { value: "0/0 ?", tone: "" },
                review: { value: "—", tone: "" },
                merge: { value: "Merged", tone: "ok" },
            },
        },
        {
            name: "reports verified review when verification is required",
            input: task("T-0001", {
                status: "ready",
                review_count: 0,
                verify_required: true,
                verified: true,
            }),
            expected: {
                work: { value: "Ready", tone: "" },
                ci: { value: "—", tone: "" },
                review: { value: "verified", tone: "" },
                merge: { value: "—", tone: "" },
            },
        },
    ],
)

test("detailModel handles a blank detail id", () => {
    // Arrange
    const detail: BoardState["detail"] = { id: "", task: null, history: [], loading: false, error: "" }

    // Act
    const actual = model.detailModel(detail, [])

    // Assert
    assert.equal(actual?.canPrev, false)
})

test("taskOrder tolerates missing state", () => {
    // Arrange
    const state = {}

    // Act
    const order = model.taskOrder(state)

    // Assert
    assert.deepEqual(order, [])
})

test("applyBoardSort resets to the default order", () => {
    // Arrange
    const sort = defaultSortFixture()

    // Act
    const reset = model.applyBoardSort(sort, "default")

    // Assert
    assert.equal(reset.active, undefined)
    assert.deepEqual(reset.columns, {})
})

test("flipBoardSort flips from the default sort when active sort is missing", () => {
    // Arrange
    const state: BoardSortState = { sync: true, columns: {}, active: undefined }

    // Act
    const flipped = model.flipBoardSort(state)

    // Assert
    assert.equal(flipped.active?.key, "updated")
    assert.equal(flipped.active?.direction, "asc")
})

test("boardModel honours a valid lane filter", () => {
    // Arrange
    const tasks = [task("T-0001", { status: "ready", updated_at: "2026-01-02T00:00:00Z" })]
    const laneState = readyState({ tasks, lane: "ready" })

    // Act
    const readyOnly = project(laneState, 0)

    // Assert
    assert.equal(readyOnly.lane, "ready")
    assert.deepEqual(
        readyOnly.listColumns!.map((column) => column.id),
        ["ready"],
    )
    assert.deepEqual(
        readyOnly.boardColumns!.map((column) => column.id),
        ["ready"],
    )
})

test("boardModel rejects an unknown lane filter", () => {
    // Arrange
    const tasks = [task("T-0001", { status: "ready", updated_at: "2026-01-02T00:00:00Z" })]
    const invalidLane = readyState({ tasks, lane: "custom" })

    // Act
    const allLanes = project(invalidLane, 0)

    // Assert
    assert.equal(allLanes.lane, "")
    assert.equal(allLanes.listColumns!.length, 1)
})

test("boardModel handles a blank plugin version", () => {
    // Arrange
    const tasks = [task("T-0001", { status: "ready", updated_at: "2026-01-02T00:00:00Z" })]
    const blankVersion = readyState({
        tasks,
        status: {
            paused: false,
            counts: { ready: 1 },
            wip: { load: 0, max_load: 4 },
            needs_tick: false,
            reasons: [],
            plugin_version: "   ",
            engine_version: "1.0.0",
            engine_protocol: 4,
        },
    })

    // Act
    const version = project(blankVersion, 0)

    // Assert
    assert.equal(version.footerVersion, "plugin ? · engine 1.0.0 · protocol 4")
})

test("boardModel projects the forced popup view button label", () => {
    // Arrange
    const base = readyState({ tasks: [task("T-0001", { status: "ready" })] })

    // Act
    const forced = project({ ...base, viewForced: true } as never, 0)

    // Assert
    assert.equal(forced.viewButtonLabel, "Popup only")
})

test("boardModel projects the compact view button label", () => {
    // Arrange
    const base = readyState({ tasks: [task("T-0001", { status: "ready" })] })

    // Act
    const compact = project({ ...base, placement: "mobile" }, 0)

    // Assert
    assert.equal(compact.viewButtonLabel, "⤢")
})

test("boardModel projects the popup view button label", () => {
    // Arrange
    const base = readyState({ tasks: [task("T-0001", { status: "ready" })] })

    // Act
    const popup = project({ ...base, viewMode: "popup", placement: "popup", width: 623 } as never, 0)

    // Assert
    assert.equal(popup.viewButtonLabel, "Side panel")
})

const TOPOLOGICAL_CYCLE_WARNING = "Dependency cycle detected; order within the cycle uses priority"

const topologicalCases: Array<{
    name: string
    tasks: BoardTask[]
    expected: { ids: string[]; hasCycle: boolean }
}> = [
    {
        name: "direct dependency",
        tasks: [task("T-B", { priority: 100, deps: ["T-A"] }), task("T-A", { priority: 1 })],
        expected: { ids: ["T-A", "T-B"], hasCycle: false },
    },
    {
        name: "transitive chain",
        tasks: [
            task("T-C", { priority: 100, deps: ["T-B"] }),
            task("T-B", { priority: 90, deps: ["T-A"] }),
            task("T-A", { priority: 1 }),
        ],
        expected: { ids: ["T-A", "T-B", "T-C"], hasCycle: false },
    },
    {
        name: "diamond",
        tasks: [
            task("T-D", { priority: 100, deps: ["T-B", "T-C"] }),
            task("T-B", { priority: 10, deps: ["T-A"] }),
            task("T-C", { priority: 20, deps: ["T-A"] }),
            task("T-A", { priority: 1 }),
        ],
        expected: { ids: ["T-A", "T-C", "T-B", "T-D"], hasCycle: false },
    },
    {
        name: "unrelated higher priority task can precede a prerequisite",
        tasks: [
            task("T-B", { priority: 50, deps: ["T-A"] }),
            task("T-A", { priority: 1 }),
            task("T-X", { priority: 100 }),
            task("T-Y", { priority: 75 }),
        ],
        expected: { ids: ["T-X", "T-Y", "T-A", "T-B"], hasCycle: false },
    },
    {
        name: "priority ties use ordinal task id",
        tasks: [
            task("T-C", { priority: 99, deps: ["T-B"] }),
            task("T-B", { priority: 5 }),
            task("T-A", { priority: 5 }),
        ],
        expected: { ids: ["T-A", "T-B", "T-C"], hasCycle: false },
    },
    {
        name: "missing dependency ids are ignored",
        tasks: [task("T-A", { priority: 5, deps: ["T-missing"] }), task("T-B", { priority: 10 })],
        expected: { ids: ["T-B", "T-A"], hasCycle: false },
    },
    {
        name: "self loop is retained with a cycle flag",
        tasks: [task("T-S", { priority: 5, deps: ["T-S"] }), task("T-X", { priority: 10 })],
        expected: { ids: ["T-X", "T-S"], hasCycle: true },
    },
    {
        name: "cycle components use component priority and member priority",
        tasks: [
            task("T-A", { priority: 1, deps: ["T-B"] }),
            task("T-B", { priority: 10, deps: ["T-A"] }),
            task("T-X", { priority: 5 }),
        ],
        expected: { ids: ["T-B", "T-A", "T-X"], hasCycle: true },
    },
    {
        name: "nonfinite priority sorts after finite priorities",
        tasks: [task("T-N", { priority: Number.NaN }), task("T-F", { priority: 5 })],
        expected: { ids: ["T-F", "T-N"], hasCycle: false },
    },
    {
        name: "cycle members with tied priorities sort by ordinal id",
        tasks: [
            task("T-C", { priority: 5, deps: ["T-B"] }),
            task("T-B", { priority: 5, deps: ["T-A"] }),
            task("T-A", { priority: 5, deps: ["T-C"] }),
        ],
        expected: { ids: ["T-A", "T-B", "T-C"], hasCycle: true },
    },
    {
        name: "cycle members with mixed priorities sort by priority",
        tasks: [
            task("T-C", { priority: 30, deps: ["T-B"] }),
            task("T-B", { priority: 10, deps: ["T-A"] }),
            task("T-A", { priority: 20, deps: ["T-C"] }),
        ],
        expected: { ids: ["T-C", "T-A", "T-B"], hasCycle: true },
    },
    {
        name: "long chain is ordered without recursion",
        tasks: Array.from({ length: 2500 }, (_, index) =>
            task(`T-${String(2499 - index).padStart(4, "0")}`, {
                priority: 1000 - index,
                deps: index === 2499 ? [] : [`T-${String(2498 - index).padStart(4, "0")}`],
            }),
        ),
        expected: {
            ids: Array.from({ length: 2500 }, (_, index) => `T-${String(index).padStart(4, "0")}`),
            hasCycle: false,
        },
    },
]

for (const entry of topologicalCases) {
    test(`topologicalOrder: ${entry.name}`, () => {
        // Arrange
        const input = entry.tasks

        // Act
        const actual = model.topologicalOrder(input)

        // Assert
        assert.deepEqual(actual, entry.expected)
    })
}

for (const entry of topologicalCases) {
    test(`parity: shared topologicalOrder: ${entry.name}`, () => {
        // Arrange
        const input = entry.tasks

        // Act
        const actual = sharedTopologicalOrder(input)

        // Assert
        assert.deepEqual(actual, entry.expected)
    })
}

function topologicalSortState(): BoardSortState {
    const sort: BoardSort = { key: "topological", direction: "asc" }
    const columns = Object.fromEntries(Object.keys(defaultSortFixture().columns).map((column) => [column, sort]))
    return { sync: true, active: sort, columns }
}

test("board model exports the topological cycle warning text", () => {
    // Arrange
    const expected = TOPOLOGICAL_CYCLE_WARNING

    // Act
    const warning = model.TOPOLOGICAL_CYCLE_WARNING

    // Assert
    assert.equal(warning, expected)
})

test("shared ui model exports the topological cycle warning text", () => {
    // Arrange
    const expected = TOPOLOGICAL_CYCLE_WARNING

    // Act
    const warning = SHARED_TOPOLOGICAL_CYCLE_WARNING

    // Assert
    assert.equal(warning, expected)
})

test("topologicalOrder orders cycle members by priority and ordinal id", () => {
    // Arrange
    const tasks = [
        task("T-C", { priority: 1, deps: ["T-A"] }),
        task("T-A", { priority: 2, deps: ["T-B"] }),
        task("T-B", { priority: 2, deps: ["T-C"] }),
    ]

    // Act
    const actual = model.topologicalOrder(tasks)

    // Assert
    assert.deepEqual(actual, { ids: ["T-A", "T-B", "T-C"], hasCycle: true })
})

test("topologicalOrder is independent of input order for cycles", () => {
    // Arrange
    const tasks = [
        task("T-C", { priority: 1, deps: ["T-A"] }),
        task("T-A", { priority: 2, deps: ["T-B"] }),
        task("T-B", { priority: 2, deps: ["T-C"] }),
    ]

    // Act
    const actual = model.topologicalOrder([...tasks].reverse())

    // Assert
    assert.deepEqual(actual, { ids: ["T-A", "T-B", "T-C"], hasCycle: true })
})

test("topologicalOrder retains every row in a cycle", () => {
    // Arrange
    const tasks = [
        task("T-C", { priority: 1, deps: ["T-A"] }),
        task("T-A", { priority: 2, deps: ["T-B"] }),
        task("T-B", { priority: 2, deps: ["T-C"] }),
    ]

    // Act
    const actual = model.topologicalOrder(tasks)

    // Assert
    assert.equal(actual.ids.length, tasks.length)
})

test("applyColumnSort fixes topological to ascending", () => {
    // Arrange
    const state = defaultSortFixture()
    const expected = { key: "topological", direction: "asc" }

    // Act
    const applied = model.applyColumnSort(state, "ready", "topological", "desc")

    // Assert
    assert.deepEqual(applied.active, expected)
    assert.deepEqual(applied.columns.ready, expected)
    assert.deepEqual(applied.columns.backlog, expected)
})

test("flipColumnSort leaves a topological column unchanged", () => {
    // Arrange
    const state = topologicalSortState()

    // Act
    const result = model.flipColumnSort(state, "ready")

    // Assert
    assert.equal(result, state)
})

test("applyBoardSort fixes topological to ascending", () => {
    // Arrange
    const state = defaultSortFixture()
    const expected = { key: "topological", direction: "asc" }

    // Act
    const applied = model.applyBoardSort(state, "topological", "desc")

    // Assert
    assert.deepEqual(applied.active, expected)
    assert.deepEqual(applied.columns.ready, expected)
})

test("flipBoardSort leaves topological sort unchanged", () => {
    // Arrange
    const state = topologicalSortState()

    // Act
    const result = model.flipBoardSort(state)

    // Assert
    assert.equal(result, state)
})

test("boardModel ranks topological lanes from the full snapshot before filtering", () => {
    // Arrange
    const tasks = [
        task("T-A", { title: "Alpha", status: "done", priority: 1 }),
        task("T-B", { title: "Zeta", status: "ready", priority: 100, deps: ["T-A"] }),
        task("T-C", { title: "Beta", status: "ready", priority: 50 }),
    ]
    const state = readyState({ tasks, filter: "eta", sort: topologicalSortState() })

    // Act
    const projected = project(state, 0)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    assert.deepEqual(
        ready?.items.map((item) => item.id),
        ["T-C", "T-B"],
    )
})

test("boardModel projects the topological sort label", () => {
    // Arrange
    const state = readyState({ tasks: [task("T-A")], sort: topologicalSortState() })

    // Act
    const projected = project(state, 0)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    assert.equal(ready?.sortLabel, "Topological sort")
    assert.equal(projected.sortLabel, "Topological sort")
})

test("boardModel hides the fixed direction glyph for topological sort", () => {
    // Arrange
    const state = readyState({ tasks: [task("T-A")], sort: topologicalSortState() })

    // Act
    const projected = project(state, 0)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    assert.equal(ready?.direction, "")
    assert.equal(ready?.hasSort, true)
})

test("boardModel ranks hidden same-lane prerequisites from the full snapshot", () => {
    // Arrange
    const tasks = [
        task("T-A", { title: "Alpha", status: "ready", priority: 1 }),
        task("T-B", { title: "Zeta", status: "ready", priority: 100, deps: ["T-A"] }),
        task("T-C", { title: "Beta", status: "ready", priority: 50 }),
    ]
    const state = readyState({ tasks, filter: "eta", sort: topologicalSortState() })

    // Act
    const projected = project(state, 0)

    // Assert
    const ready = projected.columns.find((column) => column.id === "ready")
    assert.deepEqual(
        ready?.items.map((item) => item.id),
        ["T-C", "T-B"],
    )
})

test("boardModel reports a cycle warning while topological sort is active", () => {
    // Arrange
    const tasks = [
        task("T-A", { status: "ready", priority: 1, deps: ["T-B"] }),
        task("T-B", { status: "ready", priority: 2, deps: ["T-A"] }),
    ]
    const state = readyState({ tasks, sort: topologicalSortState() })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.sortWarning, TOPOLOGICAL_CYCLE_WARNING)
})

test("boardModel omits the cycle warning for non-topological sorts", () => {
    // Arrange
    const tasks = [
        task("T-A", { status: "ready", priority: 1, deps: ["T-B"] }),
        task("T-B", { status: "ready", priority: 2, deps: ["T-A"] }),
    ]
    const state = readyState({ tasks })

    // Act
    const projected = project(state, 0)

    // Assert
    assert.equal(projected.sortWarning, "")
})

test("taskOrder follows the full-snapshot topological order across lanes", () => {
    // Arrange
    const tasks = [
        task("T-A", { status: "done", priority: 1 }),
        task("T-B", { status: "ready", priority: 100, deps: ["T-A"] }),
        task("T-C", { status: "ready", priority: 50 }),
    ]
    const state = readyState({ tasks, sort: topologicalSortState() })

    // Act
    const order = model.taskOrder(state)

    // Assert
    assert.deepEqual(order, ["T-C", "T-B", "T-A"])
})

test("sortTasks topological ignores a descending direction", () => {
    // Arrange
    const tasks = [
        task("T-B", { priority: 100, deps: ["T-A"] }),
        task("T-A", { priority: 1 }),
        task("T-C", { priority: 50 }),
    ]

    // Act
    const actual = model.sortTasks(tasks, { key: "topological", direction: "desc" }).map((entry) => entry.id)

    // Assert
    assert.deepEqual(actual, ["T-C", "T-A", "T-B"])
})

test("parity: shared sortTasks topological ignores a descending direction", () => {
    // Arrange
    const tasks = [
        task("T-B", { priority: 100, deps: ["T-A"] }),
        task("T-A", { priority: 1 }),
        task("T-C", { priority: 50 }),
    ].map((entry) => ({ ...entry, size: entry.size ?? "" }))

    // Act
    const actual = sharedSortTasks(tasks, { key: "topological", direction: "desc" }).map((entry) => entry.id)

    // Assert
    assert.deepEqual(actual, ["T-C", "T-A", "T-B"])
})

const warningCases: Array<{
    name: string
    tasks: BoardTask[]
    sorts: Parameters<typeof sharedTopologicalSortWarning>[1]
    expected: string
}> = [
    {
        name: "topological active with cycle",
        tasks: [
            task("T-A", { status: "ready", priority: 1, deps: ["T-B"] }),
            task("T-B", { status: "ready", priority: 2, deps: ["T-A"] }),
        ],
        sorts: { ready: { key: "topological", direction: "asc" } },
        expected: TOPOLOGICAL_CYCLE_WARNING,
    },
    {
        name: "non-topological active with cycle",
        tasks: [
            task("T-A", { status: "ready", priority: 1, deps: ["T-B"] }),
            task("T-B", { status: "ready", priority: 2, deps: ["T-A"] }),
        ],
        sorts: { ready: { key: "priority", direction: "desc" } },
        expected: "",
    },
    {
        name: "topological active without cycle",
        tasks: [task("T-A", { status: "ready", priority: 1 })],
        sorts: { ready: { key: "topological", direction: "asc" } },
        expected: "",
    },
    {
        name: "cycle without sorts",
        tasks: [
            task("T-A", { status: "ready", priority: 1, deps: ["T-B"] }),
            task("T-B", { status: "ready", priority: 2, deps: ["T-A"] }),
        ],
        sorts: undefined,
        expected: "",
    },
]

for (const entry of warningCases) {
    test(`topologicalSortWarning: ${entry.name}`, () => {
        // Arrange
        const input = { tasks: entry.tasks, sorts: entry.sorts }

        // Act
        const actual = sharedTopologicalSortWarning(input.tasks, input.sorts)

        // Assert
        assert.equal(actual, entry.expected)
    })
}

test("topologicalOrder keeps duplicate ids", () => {
    // Arrange
    const tasks = [
        task("T-A", { priority: 5, deps: ["T-A"] }),
        task("T-A", { priority: 5 }),
        task("T-B", { priority: 5, deps: ["T-A"] }),
    ]

    // Act
    const actual = model.topologicalOrder(tasks)

    // Assert
    assert.deepEqual(actual, { ids: ["T-A", "T-A", "T-B"], hasCycle: true })
})

test("parity: shared topologicalOrder keeps duplicate ids", () => {
    // Arrange
    const tasks = [
        task("T-A", { priority: 5, deps: ["T-A"] }),
        task("T-A", { priority: 5 }),
        task("T-B", { priority: 5, deps: ["T-A"] }),
    ]

    // Act
    const actual = sharedTopologicalOrder(tasks)

    // Assert
    assert.deepEqual(actual, { ids: ["T-A", "T-A", "T-B"], hasCycle: true })
})

test("sortTasks keeps duplicate ids in topological order", () => {
    // Arrange
    const tasks = [
        task("T-A", { priority: 5, deps: ["T-A"] }),
        task("T-A", { priority: 5 }),
        task("T-B", { priority: 5, deps: ["T-A"] }),
    ]

    // Act
    const actual = model.sortTasks(tasks, { key: "topological", direction: "desc" }).map((entry) => entry.id)

    // Assert
    assert.deepEqual(actual, ["T-A", "T-A", "T-B"])
})

test("topologicalOrder handles an empty snapshot", () => {
    // Arrange
    const empty: BoardTask[] = []

    // Act
    const actual = model.topologicalOrder(empty)

    // Assert
    assert.deepEqual(actual, { ids: [], hasCycle: false })
})

test("parity: shared topologicalOrder handles an empty snapshot", () => {
    // Arrange
    const empty: BoardTask[] = []

    // Act
    const actual = sharedTopologicalOrder(empty)

    // Assert
    assert.deepEqual(actual, { ids: [], hasCycle: false })
})

test("topologicalOrder breaks independent priority ties by ordinal id", () => {
    // Arrange
    const independent = [
        task("T-E", { priority: 20 }),
        task("T-A", { priority: 10 }),
        task("T-D", { priority: 30 }),
        task("T-B", { priority: 10 }),
        task("T-C", { priority: 20 }),
    ]

    // Act
    const actual = model.topologicalOrder(independent)

    // Assert
    assert.deepEqual(actual, {
        ids: ["T-D", "T-C", "T-E", "T-A", "T-B"],
        hasCycle: false,
    })
})

test("parity: shared topologicalOrder breaks independent priority ties by ordinal id", () => {
    // Arrange
    const independent = [
        task("T-E", { priority: 20 }),
        task("T-A", { priority: 10 }),
        task("T-D", { priority: 30 }),
        task("T-B", { priority: 10 }),
        task("T-C", { priority: 20 }),
    ]

    // Act
    const actual = sharedTopologicalOrder(independent)

    // Assert
    assert.deepEqual(actual, {
        ids: ["T-D", "T-C", "T-E", "T-A", "T-B"],
        hasCycle: false,
    })
})

test("topologicalOrder collapses duplicate edges between strongly connected components", () => {
    // Arrange
    const tasks = [
        task("T-X", { priority: 1 }),
        task("T-A", { priority: 5, deps: ["T-X", "T-B"] }),
        task("T-B", { priority: 5, deps: ["T-X", "T-A"] }),
    ]

    // Act
    const actual = model.topologicalOrder(tasks)

    // Assert
    assert.deepEqual(actual, { ids: ["T-X", "T-A", "T-B"], hasCycle: true })
})

test("parity: shared topologicalOrder collapses duplicate edges between strongly connected components", () => {
    // Arrange
    const tasks = [
        task("T-X", { priority: 1 }),
        task("T-A", { priority: 5, deps: ["T-X", "T-B"] }),
        task("T-B", { priority: 5, deps: ["T-X", "T-A"] }),
    ]

    // Act
    const actual = sharedTopologicalOrder(tasks)

    // Assert
    assert.deepEqual(actual, { ids: ["T-X", "T-A", "T-B"], hasCycle: true })
})

test("toggledColumnSorts leaves a topological column unchanged", () => {
    // Arrange
    const sorts = { ready: { key: "topological" as const, direction: "asc" as const } }

    // Act
    const toggled = sharedToggledColumnSorts(sorts, "ready")

    // Assert
    assert.equal(toggled, sorts)
})

test("shared flipColumnSort leaves a topological column unchanged", () => {
    // Arrange
    const sorts = { ready: { key: "topological" as const, direction: "asc" as const } }
    const state = { sync: true, active: sorts.ready, columns: sorts }

    // Act
    const flipped = sharedFlip(state, "ready")

    // Assert
    assert.equal(flipped.columns.ready, sorts.ready)
})

test("shared defaultDirection for topological sort is ascending", () => {
    // Arrange
    const key = "topological"

    // Act
    const direction = sharedDefaultDirection(key)

    // Assert
    assert.equal(direction, "asc")
})

test("parity: shared applyColumnSort fixes topological direction to ascending", () => {
    // Arrange
    const state = defaultSortFixture() as unknown as Parameters<typeof sharedApply>[0]
    const expected = { key: "topological", direction: "asc" }

    // Act
    const applied = sharedApply(state, "ready", "topological", "desc")

    // Assert
    assert.deepEqual(applied.active, expected)
    assert.deepEqual(applied.columns.ready, expected)
    assert.deepEqual(applied.columns.backlog, expected)
})

test("laneTasksFor orders topological lanes from the full snapshot including archived tasks", () => {
    // Arrange
    const tasks = [
        task("T-A", { status: "done", priority: 1, archived_at: "2026-01-01T00:00:00Z" }),
        task("T-B", { status: "ready", priority: 100, deps: ["T-A"] }),
        task("T-C", { status: "ready", priority: 50 }),
    ]
    const sorts = { ready: { key: "topological" as const, direction: "asc" as const } }

    // Act
    const ordered = laneTasksFor(tasks as never, "ready", "", sorts)

    // Assert
    assert.deepEqual(
        ordered.map((entry) => entry.id),
        ["T-C", "T-B"],
    )
})
