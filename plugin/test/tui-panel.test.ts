import assert from "node:assert/strict"
import test from "node:test"
import type { BoardTask } from "../src/tui-types.ts"
import { NO_TAG_FILTERS, type LaneId, type TagFilters } from "../src/tui-format.ts"
import type { ActionApi, TaskAction } from "../src/ui-actions.ts"
import { createPanelActions, scrollDetail } from "../src/tui-panel.ts"
import type { PanelActionPorts } from "../src/tui-panel.ts"

function task(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Ship the board",
        status: "ready",
        touches: ["plugin/src/tui.tsx"],
        size: "S",
        risk: "standard",
        priority: 10,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

function api(): ActionApi {
    return {
        root: "/repo",
        call: async () => ({}),
        alert: async () => {},
        confirm: async () => undefined,
        prompt: async () => undefined,
        select: async () => undefined,
        toast: () => {},
    }
}

type HarnessOptions = {
    action?: TaskAction
    selected?: BoardTask
    promptValue?: string
    tasksAfterRefresh?: BoardTask[]
    tagFilters?: TagFilters
    tagLane?: LaneId
}

function createHarness(options: HarnessOptions = {}) {
    const selected = options.selected ?? task()
    const events: string[] = []
    const opened: string[] = []
    const filters: string[] = []
    const tagCalls: string[] = []
    let refreshes = 0
    let forgotten = 0
    const ports: PanelActionPorts = {
        api,
        board: () => ({
            tasks: options.tasksAfterRefresh ?? [selected],
            query: "existing",
            tagFilters: options.tagFilters ?? NO_TAG_FILTERS,
        }),
        tagLane: () => options.tagLane,
        promptTags: async (title, value) => {
            events.push(`promptTags:${title}:${value}`)
            return options.promptValue
        },
        applyBoardTags: (tags) => {
            tagCalls.push(`board:${tags.join(",")}`)
        },
        applyLaneTags: (lane, tags) => {
            tagCalls.push(`${lane}:${tags.join(",")}`)
        },
        boardTask: () => options.selected,
        prompt: async (value) => {
            events.push(`prompt:${value}`)
            return options.promptValue
        },
        openTask: async (picked) => {
            opened.push(picked.id)
        },
        refresh: async () => {
            refreshes += 1
        },
        forgetDetail: () => {
            forgotten += 1
        },
        applyFilter: (value) => {
            filters.push(value)
        },
        chooseAction: async (_api, picked) => {
            events.push(`choose:${picked.id}`)
            return options.action
        },
        runAction: async (_api, picked, action, refresh) => {
            events.push(`run:${picked.id}:${action}`)
            await refresh()
        },
    }
    return {
        ports,
        selected,
        events,
        opened,
        filters,
        tagCalls,
        refreshes: () => refreshes,
        forgotten: () => forgotten,
    }
}

test("a show action opens the task detail without running a mutation", async () => {
    const harness = createHarness({ action: "show" })

    await createPanelActions(harness.ports).actOn(harness.selected)

    assert.deepEqual(harness.events, ["choose:T-0001"])
    assert.deepEqual(harness.opened, ["T-0001"])
})

test("a cancelled action leaves the task untouched", async () => {
    const harness = createHarness({ action: undefined })

    await createPanelActions(harness.ports).actOn(harness.selected)

    assert.deepEqual(harness.events, ["choose:T-0001"])
    assert.deepEqual(harness.opened, [])
})

test("a mutating action refreshes and reopens the surviving card", async () => {
    const harness = createHarness({ action: "claim" })

    await createPanelActions(harness.ports).actOn(harness.selected)

    assert.deepEqual(harness.events, ["choose:T-0001", "run:T-0001:claim"])
    assert.equal(harness.refreshes(), 1)
    assert.equal(harness.forgotten(), 0)
    assert.deepEqual(harness.opened, ["T-0001"])
})

test("a mutating action forgets the detail when the card disappears", async () => {
    const harness = createHarness({ action: "claim", tasksAfterRefresh: [] })

    await createPanelActions(harness.ports).actOn(harness.selected)

    assert.equal(harness.refreshes(), 1)
    assert.equal(harness.forgotten(), 1)
    assert.deepEqual(harness.opened, [])
})

test("the filter prompt applies the submitted value", async () => {
    const harness = createHarness({ promptValue: "ready" })

    await createPanelActions(harness.ports).filter()

    assert.deepEqual(harness.events, ["prompt:existing"])
    assert.deepEqual(harness.filters, ["ready"])
})

test("a cancelled filter prompt keeps the current query", async () => {
    const harness = createHarness({ promptValue: undefined })

    await createPanelActions(harness.ports).filter()

    assert.deepEqual(harness.events, ["prompt:existing"])
    assert.deepEqual(harness.filters, [])
})

test("opening the board task affects only a selected card", async () => {
    const harness = createHarness({ selected: task() })

    await createPanelActions(harness.ports).openBoardTask()

    assert.deepEqual(harness.opened, ["T-0001"])
})

test("opening the board task is inert without a selection", async () => {
    const harness = createHarness()

    await createPanelActions(harness.ports).openBoardTask()

    assert.deepEqual(harness.opened, [])
})

test("board task actions run the chooser for the selected card", async () => {
    const harness = createHarness({ selected: task(), action: "show" })

    await createPanelActions(harness.ports).actionsBoardTask()

    assert.deepEqual(harness.events, ["choose:T-0001"])
    assert.deepEqual(harness.opened, ["T-0001"])
})

test("board task actions are inert without a selection", async () => {
    const harness = createHarness()

    await createPanelActions(harness.ports).actionsBoardTask()

    assert.deepEqual(harness.events, [])
})

test("scrolling the detail moves down by the requested delta", () => {
    const scroller = { scrollTop: 2 }

    scrollDetail(scroller, 3)

    assert.equal(scroller.scrollTop, 5)
})

test("scrolling above the first line clamps at zero", () => {
    const scroller = { scrollTop: 1 }

    scrollDetail(scroller, -5)

    assert.equal(scroller.scrollTop, 0)
})

test("the board tag prompt starts from the current filter and applies the parsed tags", async () => {
    const harness = createHarness({
        promptValue: "#Core, ui",
        tagFilters: { board: ["core"], lanes: {} },
    })

    await createPanelActions(harness.ports).boardTags()

    assert.deepEqual(harness.events, ["promptTags:Filter board by tags:core"])
    assert.deepEqual(harness.tagCalls, ["board:core,ui"])
})

test("a cancelled board tag prompt keeps the current tag filter", async () => {
    const harness = createHarness()

    await createPanelActions(harness.ports).boardTags()

    assert.deepEqual(harness.tagCalls, [])
})

test("the lane tag prompt applies to the focused lane and an empty answer clears it", async () => {
    const harness = createHarness({
        promptValue: "",
        tagLane: "ready",
        tagFilters: { board: [], lanes: { ready: ["ui"] } },
    })

    await createPanelActions(harness.ports).laneTags()

    assert.deepEqual(harness.events, ["promptTags:Filter ready lane by tags:ui"])
    assert.deepEqual(harness.tagCalls, ["ready:"])
})

test("the lane tag prompt starts empty for a lane without a filter", async () => {
    const harness = createHarness({ promptValue: "x", tagLane: "doing" })

    await createPanelActions(harness.ports).laneTags()

    assert.deepEqual(harness.events, ["promptTags:Filter doing lane by tags:"])
})

test("a cancelled lane tag prompt changes nothing", async () => {
    const harness = createHarness({ tagLane: "ready" })

    await createPanelActions(harness.ports).laneTags()

    assert.deepEqual(harness.tagCalls, [])
})

test("the lane tag prompt does nothing when no lane can be targeted", async () => {
    const harness = createHarness({ promptValue: "ui" })

    await createPanelActions(harness.ports).laneTags()

    assert.deepEqual([harness.events, harness.tagCalls], [[], []])
})
