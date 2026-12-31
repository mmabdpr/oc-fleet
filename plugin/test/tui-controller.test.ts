import assert from "node:assert/strict"
import test from "node:test"
import {
    uiActionRecord,
    uiErrorRecord,
    uiViewRecord,
    withUiActionLogging,
    type BoardStatus,
    type BoardTask,
    type LoopInfo,
} from "../src/tui-types.ts"
import { laneCounts, type LaneId } from "../src/tui-format.ts"
import { defaultSortState, type ColumnSorts } from "../src/ui-model.ts"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BoardController,
    type BoardControllerModule,
    type BoardControllerPorts,
    type BoardModelModule,
    type BoardTask as PsychoscriptBoardTask,
    type ShellModule,
} from "./support/psychoscript.ts"
import type {
    DialogPort,
    EnsureResult,
    FleetActionPorts,
    FleetArgumentHandlers,
    PauseResult,
    TickResult,
    ViewMode,
} from "../src/tui-controller.ts"
import {
    BOARD_LANES,
    HELP_TEXT,
    PAGE_SIZE,
    boardTaskFor,
    orchestratorFor,
    createActionApi,
    createBoardController,
    createDialogTracker,
    createFleetActions,
    currentTaskFor,
    detailBackState,
    filteredSelection,
    focusLaneState,
    initialBoardState,
    laneTasksFor,
    loadAllTasks,
    message,
    moveLaneTarget,
    moveTaskTarget,
    nextSelectedAfterRefresh,
    openedTaskState,
    readable,
    referenceFor,
    routeFleetArgument,
    runFleetArgument,
    selectedTaskFor,
    visibleTasks,
} from "../src/tui-controller.ts"

const activeGuiModel = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const activeGuiShell = loadPsychoscript<ShellModule>(psychoscriptPath("shell.js"))
const activeGuiController = loadPsychoscript<BoardControllerModule>(psychoscriptPath("board-controller.js"))

type ActiveGuiBoardController = BoardController & { backgroundRefresh(): Promise<ReturnType<BoardController["state"]>> }

function task(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Implement the thing",
        status: "ready",
        touches: ["src/app.ts"],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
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

function status(overrides: Partial<BoardStatus> = {}): BoardStatus {
    return {
        root: "/repo",
        counts: {},
        wip: { doing: 0, max: 4, review: 0, load: 0, max_load: 8, mode: "auto" },
        needs_tick: false,
        reasons: [],
        in_flight: [],
        reviews_pending: [],
        delivery_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        generated_at: "now",
        ...overrides,
    }
}

function deferred<T>() {
    let resolve!: (value: T) => void
    let reject!: (reason?: unknown) => void
    const promise = new Promise<T>((res, rej) => {
        resolve = res
        reject = rej
    })
    return { promise, resolve, reject }
}

type DialogCall = { kind: "alert" | "confirm" | "prompt" | "select"; options: Record<string, unknown> }

function fakeDialog(
    script: {
        alerts?: unknown[]
        confirms?: unknown[]
        prompts?: unknown[]
        selects?: unknown[]
    } = {},
) {
    const calls: DialogCall[] = []
    const record = (kind: DialogCall["kind"], options: object) => {
        calls.push({ kind, options: options as unknown as Record<string, unknown> })
    }
    const take = (list: unknown[] | undefined): unknown => {
        const value = list?.shift()
        if (value instanceof Error) throw value
        return value
    }
    const port: DialogPort = {
        alert: async (options) => {
            record("alert", options)
            take(script.alerts)
        },
        confirm: async (options) => {
            record("confirm", options)
            return take(script.confirms) as boolean | undefined
        },
        prompt: async (options) => {
            record("prompt", options)
            return take(script.prompts) as string | undefined
        },
        select: async <Value>(options: { title: string; options: readonly { title: string; value: Value }[] }) => {
            record("select", options)
            return take(script.selects) as Value | undefined
        },
    }
    return { port, calls }
}

type ActionRecorder = {
    calls: Array<{ method: string; params?: Record<string, unknown> }>
    toasts: Array<{ message: string; variant?: string }>
    views: ViewMode[]
    panels: ViewMode[]
    closed: number
    focus: string[]
    navigate: string[]
    logs: string[]
    ticks: Array<{ force: boolean; parent?: string }>
    pauses: number
    resumes: number
    restarts: Array<{ expectedSession?: string; parent?: string }>
    inbox: string[]
}

type ActionOptions = {
    routeIsSession?: boolean
    openPanelResult?: boolean
    viewMode?: ViewMode
    dialog?: DialogPort
    call?: (method: string, params?: Record<string, unknown>) => Promise<unknown>
    initDirect?: () => Promise<unknown>
    ensure?: () => Promise<EnsureResult>
    loop?: () => Promise<LoopInfo>
    tick?: (input: { force: boolean; parent?: string }) => Promise<TickResult>
    pause?: () => Promise<PauseResult>
    resume?: () => Promise<unknown>
    restartLoop?: (input: { expectedSession?: string; parent?: string }) => Promise<unknown>
    currentSession?: () => string | undefined
    focusResult?: boolean
    inboxList?: (sessionID: string) => Promise<Array<{ id: string; text?: string }>>
    inboxCancel?: (sessionID: string, inboxID: string) => Promise<unknown>
}

function actionPorts(options: ActionOptions = {}) {
    const rec: ActionRecorder = {
        calls: [],
        toasts: [],
        views: [],
        panels: [],
        closed: 0,
        focus: [],
        navigate: [],
        logs: [],
        ticks: [],
        pauses: 0,
        resumes: 0,
        restarts: [],
        inbox: [],
    }
    const ports: FleetActionPorts = {
        root: () => "/repo",
        viewMode: () => options.viewMode ?? "panel",
        setViewMode: (mode) => {
            rec.views.push(mode)
        },
        routeIsSession: () => options.routeIsSession ?? true,
        openPanel: (mode) => {
            rec.panels.push(mode)
            return options.openPanelResult ?? true
        },
        closePanel: () => {
            rec.closed += 1
        },
        dialog: options.dialog ?? fakeDialog().port,
        toast: (text, variant) => {
            rec.toasts.push({ message: text, variant })
        },
        logError: (text) => {
            rec.logs.push(text)
        },
        currentSession: options.currentSession ?? (() => undefined),
        focusSession: (sessionID) => {
            rec.focus.push(sessionID)
            return options.focusResult ?? true
        },
        navigateSession: (sessionID) => {
            rec.navigate.push(sessionID)
        },
        call: async (method, params) => {
            rec.calls.push({ method, params })
            return options.call ? options.call(method, params) : {}
        },
        initDirect: options.initDirect ?? (async () => ({})),
        ensure: options.ensure ?? (async () => ({})),
        loop: options.loop ?? (async () => ({ paused: false })),
        tick: async (input) => {
            rec.ticks.push(input)
            return options.tick ? options.tick(input) : { started: true }
        },
        pause: async () => {
            rec.pauses += 1
            return options.pause ? options.pause() : { paused: true }
        },
        resume: async () => {
            rec.resumes += 1
            return options.resume ? options.resume() : {}
        },
        restartLoop: async (input: { expectedSession?: string; parent?: string }) => {
            rec.restarts.push(input)
            return options.restartLoop
                ? options.restartLoop(input)
                : { ok: true, action: "restarted", session: "S-new" }
        },
        inboxList: async (sessionID) => {
            rec.inbox.push(`list:${sessionID}`)
            return options.inboxList ? options.inboxList(sessionID) : []
        },
        inboxCancel: async (sessionID, inboxID) => {
            rec.inbox.push(`cancel:${sessionID}:${inboxID}`)
            return options.inboxCancel ? options.inboxCancel(sessionID, inboxID) : {}
        },
    }
    return { ports, rec }
}

type BoardRecorder = {
    calls: Array<{ method: string; params?: Record<string, unknown> }>
    toasts: Array<{ message: string; variant?: string }>
    focus: string[]
    navigate: string[]
    ticks: Array<{ force: boolean; parent?: string }>
    pauses: number
    resumes: number
    restarts: Array<{ expectedSession?: string; parent?: string }>
}

type BoardOptions = {
    call?: (method: string, params?: Record<string, unknown>) => Promise<unknown>
    ensure?: () => Promise<EnsureResult>
    loop?: () => Promise<LoopInfo>
    tick?: (input: { force: boolean; parent?: string }) => Promise<TickResult>
    pause?: () => Promise<PauseResult>
    resume?: () => Promise<unknown>
    restartLoop?: (input: { expectedSession?: string; parent?: string }) => Promise<unknown>
    focusResult?: boolean
    currentSession?: () => string | undefined
    sorts?: () => ColumnSorts
}

function boardPorts(options: BoardOptions = {}) {
    const rec: BoardRecorder = {
        calls: [],
        toasts: [],
        focus: [],
        navigate: [],
        ticks: [],
        pauses: 0,
        resumes: 0,
        restarts: [],
    }
    const ports = {
        call: async (method: string, params?: Record<string, unknown>) => {
            rec.calls.push({ method, params })
            if (options.call) return options.call(method, params)
            if (method === "list") return []
            if (method === "status") return status()
            return {}
        },
        ensure: options.ensure ?? (async () => ({ initialized: true })),
        loop: options.loop ?? (async () => ({ paused: false })),
        tick: async (input: { force: boolean; parent?: string }) => {
            rec.ticks.push(input)
            return options.tick ? options.tick(input) : { started: true }
        },
        pause: async () => {
            rec.pauses += 1
            return options.pause ? options.pause() : { paused: true }
        },
        resume: async () => {
            rec.resumes += 1
            return options.resume ? options.resume() : {}
        },
        restartLoop: async (input: { expectedSession?: string; parent?: string }) => {
            rec.restarts.push(input)
            return options.restartLoop
                ? options.restartLoop(input)
                : { ok: true, action: "restarted", session: "S-new" }
        },
        toast: (text: string, variant?: string) => {
            rec.toasts.push({ message: text, variant })
        },
        focusSession: (sessionID: string) => {
            rec.focus.push(sessionID)
            return options.focusResult ?? true
        },
        navigateSession: (sessionID: string) => {
            rec.navigate.push(sessionID)
        },
        currentSession: options.currentSession ?? (() => undefined),
        sorts: options.sorts,
    }
    return { ports, rec }
}

function activeGuiBoard(
    call: (method: string, params?: Record<string, unknown>) => Promise<unknown>,
    options: { loop?: BoardControllerPorts["bridge"]["query"]["loop"] } = {},
) {
    const commands: string[] = []
    const bridge: BoardControllerPorts["bridge"] = {
        query: {
            loop(root) {
                return options.loop ? options.loop(root) : Promise.resolve({ paused: false, ticks: 0 })
            },
            async call(_root, method, params) {
                return { result: await call(method, params) }
            },
        },
        command: {
            async ensure() {
                commands.push("ensure")
                return { initialized: true }
            },
            async tick() {
                commands.push("tick")
                return { started: false }
            },
            async restartLoop() {
                commands.push("restart_loop")
                return { ok: true }
            },
            async pause() {
                commands.push("pause")
                return {}
            },
            async resume() {
                commands.push("resume")
                return {}
            },
            async call(_root, method, params) {
                commands.push(method)
                return { result: await call(method, params) }
            },
        },
    }
    const controller = activeGuiController.createBoardController({
        shellFactory: activeGuiShell.createShellController,
        model: activeGuiModel,
        bridge,
        dialogs: {
            prompt: async () => null,
            select: async () => null,
            confirm: async () => false,
            alert: async () => {},
        },
        notify: () => {},
        tabs: { openSession: () => {} },
        view: {
            openSide: () => {},
            openPopup: () => {},
            closePopup: () => {},
            panelOpen: () => false,
        },
        taskDialog: {
            open: () => {},
            close: () => {},
        },
        surface: {
            availability: () => ({ narrow: false, hasShellTab: true }),
        },
        onChange: () => {},
    }) as ActiveGuiBoardController
    return { controller, commands }
}

function boardStore(initial: readonly BoardTask[]) {
    let current = [...initial]
    const sorted = () =>
        [...current].sort(
            (left, right) =>
                left.priority - right.priority ||
                left.created_at.localeCompare(right.created_at) ||
                left.id.localeCompare(right.id),
        )
    const counts = () => {
        const result: Record<string, number> = {
            backlog: 0,
            ready: 0,
            doing: 0,
            review: 0,
            blocked: 0,
            done: 0,
            cancelled: 0,
            archived: 0,
        }
        for (const item of current) {
            const lane = item.archived_at ? "archived" : item.status
            result[lane] = (result[lane] ?? 0) + 1
        }
        return result
    }
    const call = async (method: string, params: Record<string, unknown> = {}) => {
        if (method === "list") {
            const offset = Number(params.offset ?? 0)
            const limit = Number(params.limit ?? PAGE_SIZE)
            const rows = params.include_archived === true ? sorted() : sorted().filter((item) => !item.archived_at)
            return rows.slice(offset, offset + limit)
        }
        if (method === "board_tasks") {
            return sorted().filter((item) => !item.archived_at)
        }
        if (method === "status") return status({ counts: counts() })
        if (["loop_status", "stats", "quota", "sync_status"].includes(method)) return {}
        throw new Error(`unexpected engine call: ${method}`)
    }
    return {
        call,
        update(change: (tasks: BoardTask[]) => BoardTask[]) {
            current = [...change(current)]
        },
    }
}

function cardView(task: PsychoscriptBoardTask | BoardTask) {
    return {
        id: task.id,
        title: task.title,
        status: task.status,
        size: task.size,
        risk: task.risk,
        priority: task.priority,
        approvals: task.approvals,
        review_count: task.review_count,
        deps: task.deps,
        blocked_reason: task.blocked_reason,
        lease_expired: task.lease_expired,
        integrated_at: task.integrated_at,
        owner: task.owner,
        updated_at: task.updated_at,
        completed_at: task.completed_at,
        started_at: task.started_at,
        delivery: task.delivery,
    }
}

function guiBoardSorts(sorts: ColumnSorts): Record<string, { key: string; direction: "asc" | "desc" }> {
    const record: Record<string, { key: string; direction: "asc" | "desc" }> = {}
    for (const [column, sort] of Object.entries(sorts)) {
        if (sort) record[column] = { key: sort.key, direction: sort.direction }
    }
    return record
}

function columnParity(tuiTasks: readonly BoardTask[], guiTasks: readonly PsychoscriptBoardTask[], sorts: ColumnSorts) {
    const guiSorts = guiBoardSorts(sorts)
    return activeGuiModel.BOARD_COLUMNS.map((column) => {
        const lane = column.id as LaneId
        const gui = activeGuiModel.sortTasks(
            activeGuiModel.columnTasksFor([...guiTasks], lane, "", activeGuiModel.NO_TAG_FILTERS),
            activeGuiModel.columnSort(guiSorts, lane),
        )
        const tui = laneTasksFor(tuiTasks, lane, "", sorts)
        return { id: lane, gui, tui }
    })
}

function epoch(seconds: number): string {
    return new Date(Date.UTC(2026, 0, 1, 0, 0, seconds)).toISOString()
}

function parityTasks(): BoardTask[] {
    const statuses = ["backlog", "ready", "review", "blocked", "done", "cancelled"] as const
    const fillers = Array.from({ length: PAGE_SIZE }, (_, index) =>
        task({
            id: `T-${1000 + index}`,
            title: `Queued task ${index}`,
            status: statuses[index % statuses.length],
            priority: 1 + (index % 70),
            created_at: epoch(index),
            updated_at: epoch(1000 + index),
            touches: [`src/file-${index}.ts`],
            owner: index % 7 === 0 ? "worker" : undefined,
        }),
    )
    const doing = [
        task({
            id: "T-3001",
            title: "Doing alpha",
            status: "doing",
            priority: 85,
            size: "M",
            owner: "worker",
            created_at: epoch(3000),
            updated_at: epoch(3001),
            started_at: epoch(3000),
        }),
        task({
            id: "T-3002",
            title: "Doing beta",
            status: "doing",
            priority: 88,
            size: "M",
            owner: "worker",
            created_at: epoch(3002),
            updated_at: epoch(3003),
            started_at: epoch(3002),
        }),
        task({
            id: "T-3003",
            title: "Doing gamma",
            status: "doing",
            priority: 90,
            size: "S",
            created_at: epoch(3004),
            updated_at: epoch(3005),
            started_at: epoch(3004),
        }),
    ]
    const archived = task({
        id: "T-3999",
        title: "Archived task",
        status: "done",
        priority: 95,
        created_at: epoch(3990),
        updated_at: epoch(3991),
        completed_at: epoch(3991),
        archived_at: epoch(3992),
    })
    return [...fillers, ...doing, archived]
}

function assertProjectionParity(
    tuiState: ReturnType<ReturnType<typeof createBoardController>["state"]>,
    guiState: ReturnType<ActiveGuiBoardController["state"]>,
    sorts: ColumnSorts,
) {
    const tui = tuiState.tasks
    const gui = guiState.tasks
    const counts = laneCounts(tui)
    for (const column of columnParity(tui, gui, sorts)) {
        assert.deepEqual(column.tui.map(cardView), column.gui.map(cardView), `column ${column.id} cards diverged`)
        assert.equal(counts[column.id], column.gui.length, `column ${column.id} TUI count diverged`)
        assert.equal(
            tuiState.status?.counts[column.id] ?? 0,
            guiState.status?.counts?.[column.id] ?? 0,
            `column ${column.id} status counts diverged`,
        )
        assert.equal(
            guiState.status?.counts?.[column.id] ?? 0,
            column.gui.length,
            `column ${column.id} GUI count diverged`,
        )
    }
}

test("dialog tracker reports open while a dialog promise settles", async () => {
    const alert = deferred<void>()
    const select = deferred<string | undefined>()
    const port: DialogPort = {
        alert: () => alert.promise,
        confirm: async () => undefined,
        prompt: async () => undefined,
        select: <Value>() => select.promise as Promise<Value | undefined>,
    }
    const tracker = createDialogTracker()
    const tracked = tracker.wrap(port)
    assert.equal(tracker.isOpen(), false)

    const first = tracked.alert({ title: "t", message: "m" })
    assert.equal(tracker.isOpen(), true)
    const second = tracked.select({ title: "t", options: [{ title: "a", value: "a" }] })
    assert.equal(tracker.isOpen(), true)

    alert.resolve()
    await first
    assert.equal(tracker.isOpen(), true)
    select.resolve("a")
    await second
    assert.equal(tracker.isOpen(), false)
})

test("dialog tracker settles rejected dialogs and reports transitions", async () => {
    const changes: boolean[] = []
    const tracker = createDialogTracker((open) => changes.push(open))
    const failure = new Error("dialog failed")
    const port: DialogPort = {
        alert: async () => undefined,
        confirm: async () => true,
        prompt: () => Promise.reject(failure),
        select: async () => undefined,
    }
    const tracked = tracker.wrap(port)
    await assert.rejects(tracked.prompt({ title: "t" }), /dialog failed/)
    assert.equal(tracker.isOpen(), false)
    assert.deepEqual(changes, [true, false])
    assert.equal(await tracked.confirm({ title: "t", message: "m" }), true)
})

test("dialog tracker releases the count when a port throws synchronously", async () => {
    const changes: boolean[] = []
    const tracker = createDialogTracker((open) => changes.push(open))
    const port: DialogPort = {
        alert: () => {
            throw new Error("alert threw")
        },
        confirm: () => {
            throw new Error("confirm threw")
        },
        prompt: () => {
            throw new Error("prompt threw")
        },
        select: () => {
            throw new Error("select threw")
        },
    }
    const tracked = tracker.wrap(port)
    await assert.rejects(tracked.alert({ title: "t", message: "m" }), /alert threw/)
    await assert.rejects(tracked.confirm({ title: "t", message: "m" }), /confirm threw/)
    await assert.rejects(tracked.prompt({ title: "t" }), /prompt threw/)
    await assert.rejects(tracked.select({ title: "t", options: [] }), /select threw/)
    assert.equal(tracker.isOpen(), false)
    assert.deepEqual(changes, [true, false, true, false, true, false, true, false])
})

test("message and readable normalize unknown errors and values", () => {
    assert.equal(message(new Error("boom")), "boom")
    assert.equal(message({ message: "object message" }), "object message")
    assert.equal(message(42), "42")
    assert.equal(message("plain"), "plain")
    assert.equal(readable("already text"), "already text")
    assert.equal(readable({ a: 1 }), '{\n  "a": 1\n}')
    assert.equal(readable(undefined), "undefined")
})

test("referenceFor prefers sync references, then pull requests", () => {
    assert.equal(referenceFor(task({ sync_reference: "#24" })), "#24")
    assert.equal(referenceFor(task({ delivery: { pull_request_number: 8 } })), "PR #8")
    assert.equal(referenceFor(task()), "")
})

test("loadAllTasks pages, deduplicates, and stops at short or stale pages", async () => {
    const calls: Array<{ offset: number; limit: number }> = []
    const a = task({ id: "A" })
    const b = task({ id: "B" })
    const c = task({ id: "C" })
    const d = task({ id: "D" })
    const call = async (method: string, params?: Record<string, unknown>) => {
        assert.equal(method, "list")
        const offset = Number(params?.offset ?? 0)
        const limit = Number(params?.limit ?? 0)
        calls.push({ offset, limit })
        if (limit === PAGE_SIZE) return [a, b]
        if (offset === 0) return [a, b]
        if (offset === 2) return [b, c]
        return [d]
    }
    assert.deepEqual(
        (await loadAllTasks(call)).map((item) => item.id),
        ["A", "B"],
    )
    assert.deepEqual(calls[0], { offset: 0, limit: PAGE_SIZE })

    calls.length = 0
    assert.deepEqual(
        (await loadAllTasks(call, 2)).map((item) => item.id),
        ["A", "B", "C", "D"],
    )
    assert.deepEqual(
        calls.map((item) => item.offset),
        [0, 2, 4],
    )

    const stale = async () => [a, b]
    assert.deepEqual(
        (await loadAllTasks(stale, 2)).map((item) => item.id),
        ["A", "B"],
    )
})

test("routeFleetArgument maps every alias and unknown input", () => {
    // Arrange
    const cases: Array<[string | undefined, unknown]> = [
        [undefined, { kind: "open" }],
        ["", { kind: "open" }],
        ["open", { kind: "open" }],
        ["board", { kind: "open" }],
        ["  open  ", { kind: "open" }],
        ["add", { kind: "add" }],
        ["run", { kind: "run" }],
        ["tick", { kind: "run" }],
        ["loop", { kind: "loop" }],
        ["session", { kind: "loop" }],
        ["pause", { kind: "pause" }],
        ["stop", { kind: "pause" }],
        ["resume", { kind: "resume" }],
        ["restart-loop", { kind: "restart-loop" }],
        ["restart", { kind: "restart-loop" }],
        ["rules", { kind: "rules" }],
        ["glossary", { kind: "glossary" }],
        ["maintenance", { kind: "maintenance" }],
        ["reviews", { kind: "maintenance" }],
        ["postmortems", { kind: "maintenance" }],
        ["remember", { kind: "remember" }],
        ["task", { kind: "task" }],
        ["tasks", { kind: "task" }],
        ["init", { kind: "init" }],
        ["view", { kind: "toggle-view" }],
        ["toggle", { kind: "toggle-view" }],
        ["popup", { kind: "view-mode", mode: "popup" }],
        ["panel", { kind: "view-mode", mode: "panel" }],
        ["close", { kind: "close" }],
        ["hide", { kind: "close" }],
        ["sync", { kind: "board-sync" }],
        ["boardsync", { kind: "board-sync" }],
        ["refresh", { kind: "refresh" }],
        ["help", { kind: "help" }],
        ["?", { kind: "help" }],
        ["context", { kind: "context" }],
        ["status", { kind: "context" }],
        ["nope", { kind: "unknown", argument: "nope" }],
    ]

    // Act
    const routes = cases.map(([input]) => routeFleetArgument(input))

    // Assert
    assert.deepEqual(
        routes,
        cases.map(([, expected]) => expected),
    )
})

test("every documented /fleet command routes to an intent and sync means board sync", () => {
    // Arrange
    const documented = [...HELP_TEXT.matchAll(/\/fleet\s+([a-z?]+(?:\/[a-z?]+)*)/g)].flatMap((match) =>
        match[1].split("/"),
    )
    const commands = [...new Set([...documented, "sync", "boardsync", "refresh"])]

    // Act
    const routed = commands.map((command) => ({ command, route: routeFleetArgument(command) }))
    const byCommand = new Map(routed.map(({ command, route }) => [command, route]))

    // Assert
    assert.ok(documented.includes("sync"))
    assert.ok(documented.includes("refresh"))
    assert.ok(routed.every(({ route }) => route.kind !== "unknown"))
    assert.deepEqual(byCommand.get("sync"), { kind: "board-sync" })
    assert.deepEqual(byCommand.get("boardsync"), { kind: "board-sync" })
    assert.deepEqual(byCommand.get("refresh"), { kind: "refresh" })
    assert.match(HELP_TEXT, /\/fleet sync\s+board sync/)
})

test("fleet help uses the link sorts wording for the board shortcut", async () => {
    // Arrange
    const help = fakeDialog()

    // Act
    await createFleetActions(actionPorts({ dialog: help.port }).ports).help()

    // Assert
    assert.equal(help.calls[0].kind, "alert")
    assert.equal(help.calls[0].options.message, HELP_TEXT)
    assert.ok(
        HELP_TEXT.includes(
            "Board controls: t tick · p pause/resume · s sort · d direction · y link sorts · l loop · c orchestrator.",
        ),
    )
    assert.match(HELP_TEXT, /\/fleet context\s+workspace context/)
    assert.doesNotMatch(HELP_TEXT, /sort sync/i)
})

test("fleet help points to the Fleet loop instead of the loop session alias", async () => {
    // Arrange
    const help = fakeDialog()

    // Act
    await createFleetActions(actionPorts({ dialog: help.port }).ports).help()

    // Assert
    assert.match(HELP_TEXT, /\/fleet loop\s+focus the Fleet loop/)
    assert.equal(HELP_TEXT.includes("loop session"), false)
    assert.equal((help.calls[0].options.message as string).includes("loop session"), false)
})

test("runFleetArgument dispatches every intent", async () => {
    const seen: string[] = []
    const handlers: FleetArgumentHandlers = {
        open: () => void seen.push("open"),
        add: () => void seen.push("add"),
        run: () => void seen.push("run"),
        loop: () => void seen.push("loop"),
        pause: () => void seen.push("pause"),
        resume: () => void seen.push("resume"),
        restartLoop: () => void seen.push("restart-loop"),
        rules: () => void seen.push("rules"),
        glossary: () => void seen.push("glossary"),
        maintenance: () => void seen.push("maintenance"),
        remember: () => void seen.push("remember"),
        task: () => void seen.push("task"),
        init: () => void seen.push("init"),
        toggleView: () => void seen.push("toggle"),
        selectViewMode: (mode) => void seen.push(`view:${mode}`),
        close: () => void seen.push("close"),
        refresh: () => void seen.push("refresh"),
        boardSync: () => void seen.push("boardsync"),
        help: () => void seen.push("help"),
        context: () => void seen.push("context"),
        unknown: (argument) => void seen.push(`unknown:${argument}`),
    }
    const inputs = [
        "open",
        "add",
        "run",
        "loop",
        "pause",
        "resume",
        "restart-loop",
        "rules",
        "glossary",
        "maintenance",
        "remember",
        "task",
        "init",
        "view",
        "popup",
        "panel",
        "close",
        "sync",
        "boardsync",
        "refresh",
        "help",
        "context",
        "nope",
    ]

    // Act
    await Promise.all(inputs.map((input) => runFleetArgument(input, handlers)))

    // Assert
    assert.deepEqual(seen, [
        "open",
        "add",
        "run",
        "loop",
        "pause",
        "resume",
        "restart-loop",
        "rules",
        "glossary",
        "maintenance",
        "remember",
        "task",
        "init",
        "toggle",
        "view:popup",
        "view:panel",
        "close",
        "boardsync",
        "boardsync",
        "refresh",
        "help",
        "context",
        "unknown:nope",
    ])
})

test("createActionApi adapts dialog and toast ports", async () => {
    const { port, calls } = fakeDialog({ confirms: [true, true], prompts: ["value"], selects: ["picked"] })
    const rec = { calls: [] as string[], toasts: [] as string[] }
    const api = createActionApi({
        root: () => "/repo",
        call: async (method) => {
            rec.calls.push(method)
            return { ok: true }
        },
        dialog: port,
        toast: (text) => rec.toasts.push(text),
    })
    assert.equal(api.root, "/repo")
    await api.alert("Title", "Message")
    assert.equal(await api.confirm("Title", "Message"), true)
    assert.equal(await api.confirm("Title", "Message", { yes: "Y", no: "N" }), true)
    assert.equal(await api.prompt("Title"), "value")
    assert.equal(await api.prompt("Title", { value: "seed" }), undefined)
    assert.equal(await api.select("Title", [{ title: "A", value: "a" }]), "picked")
    assert.equal(await api.select("Title", [{ title: "A", value: "a" }], "a"), undefined)
    api.toast("hello", "info")
    assert.deepEqual(await api.call("status"), { ok: true })
    assert.deepEqual(rec.calls, ["status"])
    assert.deepEqual(rec.toasts, ["hello"])
    assert.deepEqual(
        calls.map((item) => item.kind),
        ["alert", "confirm", "confirm", "prompt", "prompt", "select", "select"],
    )
    assert.deepEqual(calls[1].options.label, { confirm: undefined, cancel: undefined })
    assert.deepEqual(calls[2].options.label, { confirm: "Y", cancel: "N" })
})

test("fleet actions open, close, and toggle the board panel", async () => {
    const dispatch = actionPorts({ routeIsSession: false })
    const actions = createFleetActions(dispatch.ports)
    actions.open()
    assert.deepEqual(dispatch.rec.panels, [])
    assert.equal(dispatch.rec.toasts[0].variant, "warning")

    const hidden = actionPorts({ routeIsSession: true, openPanelResult: false, viewMode: "popup" })
    createFleetActions(hidden.ports).open()
    assert.deepEqual(hidden.rec.panels, ["popup"])
    assert.match(hidden.rec.toasts[0].message, /not available/)

    const shown = actionPorts({ viewMode: "panel" })
    const shownActions = createFleetActions(shown.ports)
    shownActions.open()
    shownActions.selectViewMode("popup")
    assert.deepEqual(shown.rec.panels, ["panel"])
    assert.equal(shown.rec.closed, 1)
    assert.deepEqual(shown.rec.views, ["popup"])
    await Promise.resolve()
    assert.deepEqual(shown.rec.panels, ["panel", "popup"])

    const toggled = actionPorts({ viewMode: "panel" })
    createFleetActions(toggled.ports).toggleView()
    await Promise.resolve()
    assert.deepEqual(toggled.rec.views, ["popup"])
    assert.equal(toggled.rec.closed, 1)
    assert.deepEqual(toggled.rec.panels, ["popup"])

    const back = actionPorts({ viewMode: "popup" })
    createFleetActions(back.ports).toggleView()
    await Promise.resolve()
    assert.deepEqual(back.rec.views, ["panel"])
    assert.deepEqual(back.rec.panels, ["panel"])
})

test("fleet actions open the loop session or navigate when focus fails", async () => {
    const missing = actionPorts()
    await createFleetActions(missing.ports).openLoop()
    assert.match(missing.rec.toasts[0].message, /No Fleet loop/)

    const focused = actionPorts({ loop: async () => ({ paused: false, session: "s1" }) })
    await createFleetActions(focused.ports).openLoop()
    assert.deepEqual(focused.rec.focus, ["s1"])
    assert.deepEqual(focused.rec.navigate, [])

    const navigated = actionPorts({ loop: async () => ({ paused: false, session: "s2" }), focusResult: false })
    await createFleetActions(navigated.ports).openLoop()
    assert.deepEqual(navigated.rec.navigate, ["s2"])

    const failing = actionPorts({ loop: async () => Promise.reject(new Error("loop down")) })
    await createFleetActions(failing.ports).openLoop()
    assert.equal(failing.rec.toasts[0].message, "loop down")
})

test("init prefers the direct port when the route has no session", async () => {
    const direct: string[] = []
    const configured = actionPorts({
        routeIsSession: false,
        initDirect: async () => {
            direct.push("init")
            return {}
        },
    })
    const actions = createFleetActions(configured.ports)

    await actions.init()

    assert.deepEqual(direct, ["init"])
    assert.deepEqual(configured.rec.calls, [])
    assert.deepEqual(configured.rec.toasts, [{ message: "Fleet initialized.", variant: undefined }])
    assert.deepEqual(configured.rec.panels, [])
})

test("fleet actions init calls init and opens the board panel", async () => {
    // Arrange
    const initialized = actionPorts()

    // Act
    await createFleetActions(initialized.ports).init()

    // Assert
    assert.deepEqual(initialized.rec.calls[0], { method: "init", params: {} })
    assert.equal(initialized.rec.toasts[0].message, "Fleet initialized.")
    assert.deepEqual(initialized.rec.panels, ["panel"])
})

test("fleet actions init reports a failed init", async () => {
    // Arrange
    const initFailure = actionPorts({ call: async () => Promise.reject(new Error("init failed")) })

    // Act
    await createFleetActions(initFailure.ports).init()

    // Assert
    assert.equal(initFailure.rec.toasts[0].message, "init failed")
})

test("fleet actions run passes the parent session and force flag to tick", async () => {
    // Arrange
    const started = actionPorts({ currentSession: () => "parent" })
    started.ports.tick = async (input) => {
        started.rec.ticks.push(input)
        return { started: true, session: "loop" }
    }

    // Act
    await createFleetActions(started.ports).run()

    // Assert
    assert.deepEqual(started.rec.ticks, [{ force: true, parent: "parent" }])
    assert.equal(started.rec.toasts[0].message, "tick started")
    assert.deepEqual(started.rec.navigate, ["loop"])
})

test("fleet actions run skips navigation when the started tick has no session", async () => {
    // Arrange
    const noSession = actionPorts()
    noSession.ports.tick = async () => ({ started: true })

    // Act
    await createFleetActions(noSession.ports).run()

    // Assert
    assert.deepEqual(noSession.rec.navigate, [])
})

test("fleet actions run reports a tick reason as a warning", async () => {
    // Arrange
    const idleReason = actionPorts()
    idleReason.ports.tick = async () => ({ started: false, reason: "busy" })

    // Act
    await createFleetActions(idleReason.ports).run()

    // Assert
    assert.deepEqual(idleReason.rec.toasts[0], { message: "busy", variant: "warning" })
})

test("fleet actions run falls back when the tick has no reason", async () => {
    // Arrange
    const idle = actionPorts()
    idle.ports.tick = async () => ({ started: false })

    // Act
    await createFleetActions(idle.ports).run()

    // Assert
    assert.deepEqual(idle.rec.toasts[0], { message: "tick was not started", variant: "warning" })
})

test("fleet actions run reports a tick failure", async () => {
    // Arrange
    const tickFailure = actionPorts()
    tickFailure.ports.tick = async () => Promise.reject(new Error("tick failed"))

    // Act
    await createFleetActions(tickFailure.ports).run()

    // Assert
    assert.equal(tickFailure.rec.toasts[0].message, "tick failed")
})

test("pause clears only queued fleet tick prompts", async () => {
    // Arrange
    const paused = actionPorts({
        pause: async () => ({ paused: true, session: "loop" }),
        inboxList: async () => [
            { id: "i1", text: "fleet tick" },
            { id: "i3", text: "fleet tick (forced)" },
            { id: "i4" },
            { id: "i2", text: "a user question" },
        ],
    })

    // Act
    await createFleetActions(paused.ports).pause()

    // Assert
    assert.deepEqual(paused.rec.inbox, ["list:loop", "cancel:loop:i1", "cancel:loop:i3"])
    assert.equal(paused.rec.toasts[0].message, "Fleet auto-ticks paused. Queued ticks cleared.")
    assert.ok(paused.rec.calls.some((item) => item.method === "status"))
})

test("pause without a loop session skips the inbox", async () => {
    // Arrange
    const noSession = actionPorts({ pause: async () => ({ paused: true }) })

    // Act
    await createFleetActions(noSession.ports).pause()

    // Assert
    assert.deepEqual(noSession.rec.inbox, [])
    assert.equal(noSession.rec.toasts[0].message, "Fleet auto-ticks paused.")
})

test("pause logs an inbox failure and still reports the pause", async () => {
    // Arrange
    const inboxFailure = actionPorts({
        pause: async () => ({ paused: true, session: "loop" }),
        inboxList: async () => Promise.reject(new Error("inbox down")),
    })

    // Act
    await createFleetActions(inboxFailure.ports).pause()

    // Assert
    assert.match(inboxFailure.rec.logs[0], /cannot clear paused loop inbox: inbox down/)
    assert.equal(inboxFailure.rec.toasts[0].message, "Fleet auto-ticks paused.")
})

test("pause reports a pause failure", async () => {
    // Arrange
    const pauseFailure = actionPorts({ pause: async () => Promise.reject(new Error("pause down")) })

    // Act
    await createFleetActions(pauseFailure.ports).pause()

    // Assert
    assert.equal(pauseFailure.rec.toasts[0].message, "pause down")
})

test("resume clears the marker and refreshes status", async () => {
    // Arrange
    const resumed = actionPorts()

    // Act
    await createFleetActions(resumed.ports).resume()

    // Assert
    assert.equal(resumed.rec.toasts[0].message, "Fleet auto-ticks resumed.")
    assert.ok(resumed.rec.calls.some((item) => item.method === "status"))
})

test("resume reports a resume failure", async () => {
    // Arrange
    const resumeFailure = actionPorts({ resume: async () => Promise.reject(new Error("resume down")) })

    // Act
    await createFleetActions(resumeFailure.ports).resume()

    // Assert
    assert.equal(resumeFailure.rec.toasts[0].message, "resume down")
})

test("fleet actions delegate menus and surface rule/task errors", async () => {
    const menus = actionPorts({ dialog: fakeDialog().port })
    const actions = createFleetActions(menus.ports)
    await actions.rules()
    await actions.maintenance()
    await actions.sync()
    assert.ok(menus.rec.calls.some((item) => item.method === "sync_status"))

    const failing = actionPorts({ call: async () => Promise.reject(new Error("menu down")) })
    await createFleetActions(failing.ports).rules()
    await createFleetActions(failing.ports).maintenance()
    await createFleetActions(failing.ports).sync()
})

test("fleet actions remember a rule after every prompt", async () => {
    const saved = fakeDialog({
        prompts: ["Rule title", "Rule text", "src/**", "dotnet test"],
        selects: ["must", "requirement"],
    })
    const savedPorts = actionPorts({
        dialog: saved.port,
        call: async () => ({ id: "R-0001" }),
    })
    await createFleetActions(savedPorts.ports).remember()
    assert.equal(savedPorts.rec.toasts[0].message, "R-0001 remembered.")
    assert.deepEqual(savedPorts.rec.calls[0], {
        method: "rule_add",
        params: {
            title: "Rule title",
            text: "Rule text",
            kind: "requirement",
            severity: "must",
            enforcement: "command",
            check: "dotnet test",
            scope: "src/**",
            source: "user",
        },
    })

    const edge = fakeDialog({
        prompts: ["Rule title", "Rule text", undefined, undefined],
        selects: ["should", "policy"],
    })
    const edgePorts = actionPorts({
        dialog: edge.port,
        call: async () => ({}),
    })
    await createFleetActions(edgePorts.ports).remember()
    assert.equal(edgePorts.rec.toasts[0].message, "Rule recorded.")
    assert.equal(edgePorts.rec.calls[0].params?.enforcement, "review")
    assert.equal(edgePorts.rec.calls[0].params?.check, "")
    assert.equal(edgePorts.rec.calls[0].params?.scope, "")

    const aborts = [
        fakeDialog({ prompts: [undefined] }),
        fakeDialog({ prompts: ["   "] }),
        fakeDialog({ prompts: ["title", undefined] }),
        fakeDialog({ prompts: ["title", "text"], selects: [undefined] }),
        fakeDialog({ prompts: ["title", "text", "scope"], selects: ["must", undefined] }),
    ]
    for (const scripted of aborts) {
        const dispatch = actionPorts({ dialog: scripted.port })
        await createFleetActions(dispatch.ports).remember()
        assert.equal(dispatch.rec.calls.length, 0)
    }

    const failure = fakeDialog({ prompts: ["title", "text"], selects: ["must", "policy"] })
    const failed = actionPorts({
        dialog: failure.port,
        call: async () => Promise.reject(new Error("save failed")),
    })
    await createFleetActions(failed.ports).remember()
    assert.equal(failed.rec.toasts[0].message, "save failed")
})

test("fleet actions add tasks with and without acceptance criteria", async () => {
    const ready = fakeDialog({ prompts: ["Task title", "Acceptance text"] })
    const readyPorts = actionPorts({
        dialog: ready.port,
        call: async () => ({ id: "T-9", status: "ready" }),
    })
    await createFleetActions(readyPorts.ports).add()
    assert.equal(readyPorts.rec.toasts[0].message, "T-9 created (ready).")
    assert.deepEqual(readyPorts.rec.calls[0], {
        method: "add",
        params: { title: "Task title", acceptance: "Acceptance text", ready: true },
    })

    const backlog = fakeDialog({ prompts: ["Task title", undefined] })
    const backlogPorts = actionPorts({ dialog: backlog.port, call: async () => ({}) })
    await createFleetActions(backlogPorts.ports).add()
    assert.equal(backlogPorts.rec.toasts[0].message, "Task created.")
    assert.deepEqual(backlogPorts.rec.calls[0], {
        method: "add",
        params: { title: "Task title", acceptance: "", ready: false },
    })

    const noStatus = fakeDialog({ prompts: ["Task title", "accept"] })
    const noStatusPorts = actionPorts({ dialog: noStatus.port, call: async () => ({ id: "T-10" }) })
    await createFleetActions(noStatusPorts.ports).add()
    assert.equal(noStatusPorts.rec.toasts[0].message, "T-10 created (backlog).")

    for (const prompts of [[undefined], ["   "]]) {
        const abort = actionPorts({ dialog: fakeDialog({ prompts }).port })
        await createFleetActions(abort.ports).add()
        assert.equal(abort.rec.calls.length, 0)
    }

    const failure = actionPorts({
        dialog: fakeDialog({ prompts: ["Task title", "accept"] }).port,
        call: async () => Promise.reject(new Error("add failed")),
    })
    await createFleetActions(failure.ports).add()
    assert.equal(failure.rec.toasts[0].message, "add failed")
})

test("fleet actions select a task and hand it to the task menu", async () => {
    const listed = task({ id: "T-1", title: "One" })

    const empty = actionPorts({ call: async () => [] })
    await createFleetActions(empty.ports).task()
    assert.match(empty.rec.toasts[0].message, /no tasks/)

    const broken = actionPorts({ call: async () => Promise.reject(new Error("list down")) })
    await createFleetActions(broken.ports).task()
    assert.equal(broken.rec.toasts[0].message, "list down")

    const cancelled = actionPorts({
        dialog: fakeDialog({ selects: [undefined] }).port,
        call: async () => [listed],
    })
    await createFleetActions(cancelled.ports).task()
    assert.equal(cancelled.rec.toasts.length, 0)

    const noAction = actionPorts({
        dialog: fakeDialog({ selects: ["T-1", undefined] }).port,
        call: async (method) => (method === "list" ? [listed] : listed),
    })
    await createFleetActions(noAction.ports).task()
    assert.equal(noAction.rec.toasts.length, 0)

    const shown = actionPorts({
        dialog: fakeDialog({ selects: ["T-1", "show"] }).port,
        call: async (method) => (method === "list" ? [listed] : listed),
    })
    await createFleetActions(shown.ports).task()
    assert.equal(shown.rec.calls.at(-1)?.method, "show")
    assert.ok(shown.rec.toasts.length === 0)

    const acted = actionPorts({
        dialog: fakeDialog({ selects: ["T-1", "claim"], prompts: ["tui"] }).port,
        call: async (method) => (method === "list" ? [listed] : listed),
    })
    await createFleetActions(acted.ports).task()
    assert.ok(acted.rec.calls.some((item) => item.method === "claim"))
    assert.equal(acted.rec.toasts.at(-1)?.message, "T-1 claimed")
})

test("fleet actions show help with the TUI key hints", async () => {
    // Arrange
    const help = fakeDialog()

    // Act
    await createFleetActions(actionPorts({ dialog: help.port }).ports).help()

    // Assert
    assert.equal(help.calls[0].options.title, "Fleet: TUI help")
    assert.equal(help.calls[0].options.message, HELP_TEXT)
    assert.match(HELP_TEXT, /Board: ↑↓ task/)
})

test("fleet actions show the workspace context dialog", async () => {
    // Arrange
    const context = fakeDialog()

    // Act
    await createFleetActions(
        actionPorts({ dialog: context.port, call: async () => ({ text: "workspace context" }) }).ports,
    ).showContext()

    // Assert
    assert.equal(context.calls[0].options.title, "Fleet: workspace context")
    assert.equal(context.calls[0].options.message, "workspace context")
})

test("fleet actions report no context when the workspace returns none", async () => {
    // Arrange
    const noContext = fakeDialog()

    // Act
    await createFleetActions(actionPorts({ dialog: noContext.port, call: async () => ({}) }).ports).showContext()

    // Assert
    assert.equal(noContext.calls[0].options.message, "No context.")
})

test("fleet actions report a workspace context failure as a toast", async () => {
    // Arrange
    const failed = actionPorts({ call: async () => Promise.reject(new Error("context down")) })

    // Act
    await createFleetActions(failed.ports).showContext()

    // Assert
    assert.equal(failed.rec.toasts[0].message, "context down")
})

test("fleet actions select the popup view mode through handleArgument", async () => {
    // Arrange
    const view = actionPorts()

    // Act
    await createFleetActions(view.ports).handleArgument("popup")
    await Promise.resolve()

    // Assert
    assert.deepEqual(view.rec.views, ["popup"])
    assert.equal(view.rec.closed, 1)
    assert.deepEqual(view.rec.panels, ["popup"])
})

test("glossary command lists sorted active terms with aliases and only queries the list", async () => {
    // Arrange
    const dialog = fakeDialog()
    const view = actionPorts({
        dialog: dialog.port,
        call: async () => ({
            terms: [
                { term: "Zeta", definition: "Last placeholder.", aliases: [] },
                { term: "alpha", definition: "First placeholder.", aliases: ["alp", "aa"] },
                { term: "old", definition: "Gone.", status: "archived" },
            ],
        }),
    })

    // Act
    await createFleetActions(view.ports).handleArgument("glossary")

    // Assert
    assert.deepEqual(
        view.rec.calls.map((call) => call.method),
        ["glossary"],
    )
    assert.equal(dialog.calls[0].kind, "alert")
    assert.equal(
        dialog.calls[0].options.message,
        ["alpha", "  First placeholder.", "  avoid: alp, aa", "", "Zeta", "  Last placeholder."].join("\n"),
    )
})

test("glossary command reports a failed query as an unavailable view", async () => {
    // Arrange
    const dialog = fakeDialog()
    const view = actionPorts({
        dialog: dialog.port,
        call: async () => {
            throw new Error("engine down")
        },
    })

    // Act
    await createFleetActions(view.ports).handleArgument("glossary")

    // Assert
    assert.equal(dialog.calls[0].options.message, "Glossary unavailable: engine down")
})

test("glossary command shows an empty notice when the response has no terms", async () => {
    // Arrange
    const dialog = fakeDialog()
    const view = actionPorts({ dialog: dialog.port, call: async () => ({}) })

    // Act
    await createFleetActions(view.ports).handleArgument("glossary")

    // Assert
    assert.equal(dialog.calls[0].options.message, "No glossary terms recorded.")
})

test("fleet actions show help through handleArgument", async () => {
    // Arrange
    const help = fakeDialog()

    // Act
    await createFleetActions(actionPorts({ dialog: help.port }).ports).handleArgument("help")

    // Assert
    assert.equal(help.calls[0].kind, "alert")
    assert.equal(help.calls[0].options.title, "Fleet: TUI help")
})

test("fleet actions warn about unknown commands through handleArgument", async () => {
    // Arrange
    const unknown = actionPorts()

    // Act
    await createFleetActions(unknown.ports).handleArgument("nope")

    // Assert
    assert.deepEqual(unknown.rec.toasts[0], { message: "Unknown fleet command: nope", variant: "warning" })
})

test("fleet actions refresh the board through handleArgument", async () => {
    // Arrange
    const refreshed = actionPorts({
        call: async (method) => {
            if (method === "status") return status()
            return {}
        },
    })

    // Act
    await createFleetActions(refreshed.ports).handleArgument("refresh")

    // Assert
    assert.deepEqual(refreshed.rec.toasts[0], { message: "Board refreshed.", variant: undefined })
})

test("fleet actions report ensure failures on refresh", async () => {
    // Arrange
    const ensureFailure = actionPorts({ ensure: async () => Promise.reject(new Error("ensure down")) })

    // Act
    await createFleetActions(ensureFailure.ports).handleArgument("refresh")

    // Assert
    assert.equal(ensureFailure.rec.toasts[0].message, "ensure down")
})

test("fleet actions report status failures on refresh after a successful ensure", async () => {
    // Arrange
    const statusFailure = actionPorts({ call: async () => Promise.reject(new Error("status down")) })

    // Act
    await createFleetActions(statusFailure.ports).handleArgument("refresh")

    // Assert
    assert.equal(statusFailure.rec.toasts[0].message, "status down")
    assert.deepEqual(statusFailure.rec.toasts[1], { message: "Board refreshed.", variant: undefined })
})

test("fleet actions route sync to the board sync menu", async () => {
    // Arrange
    const syncDialog = fakeDialog({ selects: [undefined] })
    const sync = actionPorts({
        dialog: syncDialog.port,
        call: async (method) =>
            method === "sync_status"
                ? {
                      config_exists: false,
                      config: { provider: "github", mode: "plan", enabled: false, board: {}, mapping: {} },
                      link_count: 0,
                      by_status: {},
                      state: { conflicts: 0 },
                  }
                : {},
    })

    // Act
    await createFleetActions(sync.ports).handleArgument("sync")

    // Assert
    assert.equal(sync.rec.calls[0].method, "sync_status")
    assert.equal(syncDialog.calls[0].options.title, "Board sync")
})

test("fleet actions report an ensure failure before opening board sync", async () => {
    // Arrange
    const ensureFailure = actionPorts({ ensure: async () => Promise.reject(new Error("ensure down")) })

    // Act
    await createFleetActions(ensureFailure.ports).handleArgument("sync")

    // Assert
    assert.equal(ensureFailure.rec.toasts[0].message, "ensure down")
    assert.equal(ensureFailure.rec.calls.length, 0)
})

test("fleet actions select popup and panel presentations and reopen the board", async () => {
    for (const mode of ["popup", "panel"] as const) {
        const closed = actionPorts({ viewMode: mode === "popup" ? "panel" : "popup" })
        await createFleetActions(closed.ports).handleArgument(mode)
        assert.deepEqual(closed.rec.views, [mode])
        assert.equal(closed.rec.closed, 1)
        assert.deepEqual(closed.rec.panels, [mode])

        const open = actionPorts({ viewMode: "panel" })
        const actions = createFleetActions(open.ports)
        actions.open()
        open.rec.panels.length = 0
        await actions.handleArgument(mode)
        assert.deepEqual(open.rec.views, [mode])
        assert.equal(open.rec.closed, 1)
        assert.deepEqual(open.rec.panels, [mode])

        const noSession = actionPorts({ routeIsSession: false })
        await createFleetActions(noSession.ports).handleArgument(mode)
        assert.deepEqual(noSession.rec.views, [mode])
        assert.equal(noSession.rec.closed, 1)
        assert.deepEqual(noSession.rec.panels, [])
        assert.match(noSession.rec.toasts[0].message, /Open a session first/)
    }
})

test("pure board helpers select, merge, and navigate without host state", () => {
    const ready = task({ id: "R", status: "ready" })
    const doing = task({ id: "D", status: "doing" })
    const archived = task({ id: "A", status: "done", archived_at: "2026-01-02T00:00:00Z" })
    const tasks = [ready, doing, archived]

    assert.deepEqual(
        visibleTasks(tasks, "").map((item) => item.id),
        ["R", "D"],
    )
    assert.deepEqual(
        laneTasksFor(tasks, "archived", "").map((item) => item.id),
        ["A"],
    )
    assert.equal(currentTaskFor(tasks, "", "D")?.id, "D")
    assert.equal(currentTaskFor(tasks, "", "missing")?.id, "R")
    assert.equal(selectedTaskFor(tasks, "", "missing")?.id, "R")
    assert.equal(boardTaskFor(tasks, "ready", "", "D")?.id, "R")
    assert.equal(boardTaskFor(tasks, "all", "", "D")?.id, "D")
    assert.equal(boardTaskFor(tasks, "blocked", "", null), undefined)

    assert.equal(nextSelectedAfterRefresh(tasks, "all", "", "D"), "D")
    assert.equal(nextSelectedAfterRefresh(tasks, "ready", "", "missing"), "R")
    assert.equal(nextSelectedAfterRefresh([], "all", "", null), null)

    assert.deepEqual(focusLaneState(tasks, "blocked", "", "D"), { lane: "blocked", selectedId: null })
    assert.deepEqual(focusLaneState(tasks, "ready", "", "D"), { lane: "ready", selectedId: "R" })
    assert.deepEqual(focusLaneState(tasks, "ready", "", "R"), { lane: "ready", selectedId: "R" })

    assert.equal(moveLaneTarget("all", 1), "backlog")
    assert.equal(moveLaneTarget("all", -1), "archived")
    assert.equal(moveLaneTarget("backlog", -1), "archived")
    assert.equal(moveLaneTarget("archived", 1), "backlog")

    assert.equal(moveTaskTarget([], "all", "", null, 1), null)
    assert.deepEqual(moveTaskTarget(tasks, "all", "", null, 1), { lane: "ready", selectedId: "R" })
    assert.deepEqual(moveTaskTarget(tasks, "all", "", null, -1), { lane: "doing", selectedId: "D" })
    assert.deepEqual(moveTaskTarget(tasks, "all", "", "R", 1), { lane: "doing", selectedId: "D" })
    assert.deepEqual(moveTaskTarget(tasks, "ready", "", null, 1), { lane: "ready", selectedId: "R" })
    assert.deepEqual(moveTaskTarget(tasks, "ready", "", null, -1), { lane: "ready", selectedId: "R" })
    assert.deepEqual(moveTaskTarget(tasks, "ready", "", "R", 1), { lane: "ready", selectedId: "R" })
    assert.deepEqual(moveTaskTarget(tasks, "blocked", "", "D", 1), { lane: "done", selectedId: null })
    assert.deepEqual(moveTaskTarget(tasks, "blocked", "", "D", -1), { lane: "review", selectedId: null })

    assert.deepEqual(detailBackState([]), { detail: null, trail: [] })
    assert.deepEqual(detailBackState([ready, doing]), { detail: doing, trail: [ready] })

    assert.equal(filteredSelection(tasks, "ready", "", "R"), "R")
    assert.equal(filteredSelection(tasks, "ready", "", "D"), "R")
    assert.equal(filteredSelection([], "ready", "", "D"), null)

    assert.deepEqual(openedTaskState({ lane: "all", selectedId: null, detail: null, trail: [] }, doing), {
        lane: "doing",
        selectedId: "D",
        detail: doing,
        trail: [],
    })
    const weird = task({ id: "W", status: "unknown" })
    assert.equal(openedTaskState({ lane: "all", selectedId: null, detail: null, trail: [] }, weird).lane, "all")
    assert.deepEqual(openedTaskState({ lane: "all", selectedId: null, detail: null, trail: [ready] }, doing).trail, [
        ready,
    ])
    assert.deepEqual(openedTaskState({ lane: "ready", selectedId: "R", detail: ready, trail: [] }, doing).trail, [
        ready,
    ])
    assert.deepEqual(openedTaskState({ lane: "ready", selectedId: "R", detail: ready, trail: [] }, ready).trail, [])
})

test("orchestratorFor returns undefined without a loop", () => {
    // Arrange
    const loop = null

    // Act
    const parent = orchestratorFor(loop, "s")

    // Assert
    assert.equal(parent, undefined)
})

test("orchestratorFor returns undefined without a loop parent", () => {
    // Arrange
    const loop: LoopInfo = { paused: false }

    // Act
    const parent = orchestratorFor(loop, "s")

    // Assert
    assert.equal(parent, undefined)
})

test("orchestratorFor hides a parent that is the current session", () => {
    // Arrange
    const loop: LoopInfo = { paused: false, parent: "p" }

    // Act
    const parent = orchestratorFor(loop, "p")

    // Assert
    assert.equal(parent, undefined)
})

test("orchestratorFor returns the loop parent for another session", () => {
    // Arrange
    const loop: LoopInfo = { paused: false, parent: "p" }

    // Act
    const parent = orchestratorFor(loop, "s")

    // Assert
    assert.equal(parent, "p")
})

test("focusLaneState selects the visually first card under a column sort", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const focused = focusLaneState(tasks, "ready", "", null, sorts)

    // Assert
    assert.deepEqual(focused, { lane: "ready", selectedId: "T-2" })
})

test("moveTaskTarget follows the displayed column order", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const target = moveTaskTarget(tasks, "ready", "", "T-2", 1, sorts)

    // Assert
    assert.deepEqual(target, { lane: "ready", selectedId: "T-1" })
})

test("moveTaskTarget follows sorted lanes in the all view", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const target = moveTaskTarget(tasks, "all", "", null, 1, sorts)

    // Assert
    assert.deepEqual(target, { lane: "ready", selectedId: "T-2" })
})

test("moveTaskTarget follows topological sort in the all view", () => {
    // Arrange
    const prerequisite = task({ id: "T-1", status: "ready", priority: 1 })
    const dependent = task({ id: "T-2", status: "ready", priority: 100, deps: ["T-1"] })
    const sorts: ColumnSorts = { ready: { key: "topological", direction: "asc" } }

    // Act
    const target = moveTaskTarget([dependent, prerequisite], "all", "", null, 1, sorts)

    // Assert
    assert.deepEqual(target, { lane: "ready", selectedId: "T-1" })
})

test("visibleTasks orders tasks by topological sort when active", () => {
    // Arrange
    const prerequisite = task({ id: "T-1", status: "ready", priority: 1 })
    const dependent = task({ id: "T-2", status: "ready", priority: 100, deps: ["T-1"] })
    const sorts: ColumnSorts = { ready: { key: "topological", direction: "asc" } }

    // Act
    const visible = visibleTasks([dependent, prerequisite], "", sorts)

    // Assert
    assert.deepEqual(
        visible.map((item) => item.id),
        ["T-1", "T-2"],
    )
})

test("visibleTasks orders tasks by the active column sorts when provided", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const visible = visibleTasks(tasks, "", sorts)

    // Assert
    assert.deepEqual(
        visible.map((item) => item.id),
        ["T-2", "T-1"],
    )
})

test("currentTaskFor falls back to the visually first sorted task", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const current = currentTaskFor(tasks, "", "missing", sorts)

    // Assert
    assert.equal(current?.id, "T-2")
})

test("boardTaskFor resolves the visually first sorted card in a lane", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const current = boardTaskFor(tasks, "ready", "", null, sorts)

    // Assert
    assert.equal(current?.id, "T-2")
})

test("nextSelectedAfterRefresh picks the visually first sorted card", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const selected = nextSelectedAfterRefresh(tasks, "ready", "", "missing", sorts)

    // Assert
    assert.equal(selected, "T-2")
})

test("filteredSelection picks the visually first sorted card", () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const tasks = [engineFirst, engineSecond]
    const sorts: ColumnSorts = { ready: { key: "priority", direction: "asc" } }

    // Act
    const selected = filteredSelection(tasks, "all", "", "missing", sorts)

    // Assert
    assert.equal(selected, "T-2")
})

test("board controller navigation follows the active column sorts", async () => {
    // Arrange
    const engineFirst = task({ id: "T-1", status: "ready", priority: 30 })
    const engineSecond = task({ id: "T-2", status: "ready", priority: 10 })
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [engineFirst, engineSecond] : method === "status" ? status() : {}),
        sorts: () => ({ ready: { key: "priority", direction: "asc" } }),
    })
    const controller = createBoardController(ports)
    await controller.refresh()
    controller.selectTask(null)

    // Act
    controller.moveTask(1)

    // Assert
    assert.equal(controller.state().selectedId, "T-2")
})

test("board controller starts empty and notifies subscribers", async () => {
    const { ports } = boardPorts()
    const controller = createBoardController(ports)
    assert.deepEqual(controller.state(), initialBoardState())
    assert.equal(controller.currentSession(), undefined)

    const seen: string[] = []
    const unsubscribe = controller.subscribe((next) => seen.push(next.lane))
    controller.setLane("ready")
    assert.deepEqual(seen, ["ready"])
    unsubscribe()
    controller.setLane("doing")
    assert.deepEqual(seen, ["ready"])
})

test("board controller refresh loads the board and optional panels", async () => {
    const ready = task({ id: "T-1", status: "ready" })
    const loop: LoopInfo = { paused: false, session: "loop", running: true }
    const { ports, rec } = boardPorts({
        call: async (method) => {
            if (method === "list") return [ready]
            if (method === "status") return status({ counts: { ready: 1 } })
            if (method === "loop_status") return { phase: "idle" }
            if (method === "stats") return { throughput_7d: 3 }
            if (method === "quota") return { degraded: false }
            if (method === "sync_status") return { config_exists: false }
            return {}
        },
        loop: async () => loop,
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    const state = controller.state()
    assert.equal(state.loaded, true)
    assert.equal(state.loading, false)
    assert.equal(state.selectedId, "T-1")
    assert.equal(state.tasks.length, 1)
    assert.equal(state.status?.counts.ready, 1)
    assert.equal(state.loop, loop)
    assert.deepEqual(state.loopState, { phase: "idle" })
    assert.deepEqual(state.stats, { throughput_7d: 3 })
    assert.deepEqual(state.quota, { degraded: false })
    assert.deepEqual(state.sync, { config_exists: false })
    assert.deepEqual(
        rec.calls.map((item) => item.method),
        ["list", "status", "loop_status", "stats", "quota", "sync_status"],
    )
})

test("board controller refresh loads every page and keeps a later-page archived selection", async () => {
    // Arrange
    const all = Array.from({ length: PAGE_SIZE + 2 }, (_, index) =>
        task({
            id: `T-${index}`,
            status: index === PAGE_SIZE + 1 ? "done" : "ready",
            archived_at: index === PAGE_SIZE + 1 ? "2026-01-02T00:00:00Z" : undefined,
        }),
    )
    const offsets: number[] = []
    const { ports } = boardPorts({
        call: async (method, params) => {
            if (method === "list") {
                const offset = Number(params?.offset ?? 0)
                offsets.push(offset)
                const limit = Number(params?.limit ?? PAGE_SIZE)
                return all.slice(offset, offset + limit)
            }
            if (method === "status") return status()
            return {}
        },
    })
    const controller = createBoardController(ports)
    controller.setLane("archived")
    controller.selectTask(`T-${PAGE_SIZE + 1}`)

    // Act
    await controller.refresh()

    // Assert
    assert.equal(controller.state().tasks.length, PAGE_SIZE + 2)
    assert.equal(controller.state().selectedId, `T-${PAGE_SIZE + 1}`)
    assert.deepEqual(offsets, [0, PAGE_SIZE])
    assert.equal(controller.state().tasks.at(-1)?.id, `T-${PAGE_SIZE + 1}`)
})

test("board controller refresh suppresses the loading flag for silent polls", async () => {
    const { ports } = boardPorts()
    const controller = createBoardController(ports)
    const states: boolean[] = []
    controller.subscribe((next) => states.push(next.loading))

    await controller.refresh()
    assert.ok(states.includes(true))

    states.length = 0
    await controller.refresh(false, true)
    assert.equal(states.includes(false), true)
    assert.equal(states.includes(true), false)

    const unloaded = createBoardController(boardPorts().ports)
    const unloadedStates: boolean[] = []
    unloaded.subscribe((next) => unloadedStates.push(next.loading))
    await unloaded.refresh(false, true)
    assert.ok(unloadedStates.includes(true))
})

test("board controller ignores stale optional updates from an older refresh", async () => {
    const staleStats = deferred<unknown>()
    let statsCall = 0
    const { ports } = boardPorts({
        call: async (method) => {
            if (method === "list") return []
            if (method === "status") return status()
            if (method === "stats") {
                statsCall += 1
                return statsCall === 1 ? staleStats.promise : { newer: true }
            }
            return {}
        },
    })
    const controller = createBoardController(ports)
    const first = controller.refresh()
    await new Promise((resolve) => setTimeout(resolve, 0))
    await controller.refresh()
    staleStats.resolve({ stale: true })
    await first
    assert.deepEqual(controller.state().stats, { newer: true })
})

test("board controller refresh guards concurrent and missing-board calls", async () => {
    const list = deferred<BoardTask[]>()
    const { ports, rec } = boardPorts({
        call: async (method) => {
            if (method === "list") return list.promise
            if (method === "status") return status()
            return {}
        },
    })
    const controller = createBoardController(ports)
    const first = controller.refresh()
    await controller.refresh()
    assert.equal(rec.calls.filter((item) => item.method === "list").length, 1)
    list.resolve([])
    await first

    const missing = boardPorts({ call: async () => Promise.reject(new Error("board not initialized")) })
    const missingController = createBoardController(missing.ports)
    await missingController.refresh()
    assert.equal(missingController.state().fleetMissing, true)
    const before = missing.rec.calls.length
    await missingController.refresh()
    assert.equal(missing.rec.calls.length, before)
})

test("board controller refresh checks the engine and maps failures", async () => {
    const uninitialized = boardPorts({ ensure: async () => ({ initialized: false }) })
    const missingController = createBoardController(uninitialized.ports)
    await missingController.refresh(true)
    assert.equal(missingController.state().fleetMissing, true)
    assert.equal(missingController.state().loading, false)
    assert.equal(uninitialized.rec.calls.length, 0)

    const missingEngine = boardPorts({ ensure: async () => Promise.reject(new Error("not initialized")) })
    const missingEngineController = createBoardController(missingEngine.ports)
    await missingEngineController.refresh(true)
    assert.equal(missingEngineController.state().fleetMissing, true)

    const brokenEngine = boardPorts({ ensure: async () => Promise.reject(new Error("engine boom")) })
    const brokenController = createBoardController(brokenEngine.ports)
    await brokenController.refresh(true)
    assert.equal(brokenController.state().error, "engine boom")
    assert.equal(brokenController.state().loading, false)
    assert.equal(brokenEngine.rec.calls.length, 0)
})

test("board controller refresh maps board, status, and loop failures", async () => {
    const boardMissing = boardPorts({
        call: async (method) => (method === "list" ? Promise.reject(new Error("no fleet board")) : {}),
    })
    const boardMissingController = createBoardController(boardMissing.ports)
    await boardMissingController.refresh()
    assert.equal(boardMissingController.state().fleetMissing, true)

    const boardBroken = boardPorts({
        call: async (method) => (method === "list" ? Promise.reject(new Error("list boom")) : {}),
    })
    const boardBrokenController = createBoardController(boardBroken.ports)
    await boardBrokenController.refresh()
    assert.equal(boardBrokenController.state().error, "list boom")

    const statusMissing = boardPorts({
        call: async (method) => {
            if (method === "list") return []
            if (method === "status") return Promise.reject(new Error("board does not exist"))
            return {}
        },
    })
    const statusMissingController = createBoardController(statusMissing.ports)
    await statusMissingController.refresh()
    assert.equal(statusMissingController.state().fleetMissing, true)

    const statusBroken = boardPorts({
        call: async (method) => {
            if (method === "list") return []
            if (method === "status") return Promise.reject(new Error("status boom"))
            return {}
        },
    })
    const statusBrokenController = createBoardController(statusBroken.ports)
    await statusBrokenController.refresh()
    assert.equal(statusBrokenController.state().error, "status boom")
    assert.equal(statusBrokenController.state().loading, false)

    const bothBroken = boardPorts({
        call: async (method) => {
            if (method === "list") return Promise.reject(new Error("list boom"))
            if (method === "status") return Promise.reject(new Error("status boom"))
            return {}
        },
    })
    const bothBrokenController = createBoardController(bothBroken.ports)
    await bothBrokenController.refresh()
    assert.equal(bothBrokenController.state().error, "list boom")

    const loopMissing = boardPorts({
        loop: async () => Promise.reject(new Error("board is missing")),
    })
    const loopMissingController = createBoardController(loopMissing.ports)
    await loopMissingController.refresh()
    assert.equal(loopMissingController.state().fleetMissing, true)

    const loopBroken = boardPorts({ loop: async () => Promise.reject(new Error("loop boom")) })
    const loopBrokenController = createBoardController(loopBroken.ports)
    await loopBrokenController.refresh()
    assert.equal(loopBrokenController.state().error, null)
    assert.equal(loopBrokenController.state().loading, false)
})

test("board controller refresh ignores rejected optional panels", async () => {
    const { ports } = boardPorts({
        call: async (method) => {
            if (method === "list") return []
            if (method === "status") return status()
            if (method === "loop_status") return { phase: "idle" }
            if (method === "stats") return Promise.reject(new Error("stats down"))
            if (method === "quota") return { degraded: true }
            if (method === "sync_status") return Promise.reject(new Error("sync down"))
            return {}
        },
    })
    const controller = createBoardController(ports)
    await controller.refresh()
    assert.deepEqual(controller.state().loopState, { phase: "idle" })
    assert.equal(controller.state().stats, null)
    assert.deepEqual(controller.state().quota, { degraded: true })
    assert.equal(controller.state().sync, null)
})

test("board controller ensureAndRefresh only toasts a clean refresh", async () => {
    const clean = boardPorts()
    const cleanController = createBoardController(clean.ports)
    await cleanController.ensureAndRefresh()
    assert.deepEqual(clean.rec.toasts, [{ message: "Board refreshed.", variant: undefined }])

    const error = boardPorts({
        call: async (method) => (method === "list" ? Promise.reject(new Error("list boom")) : {}),
    })
    const errorController = createBoardController(error.ports)
    await errorController.ensureAndRefresh()
    assert.deepEqual(error.rec.toasts, [])

    const missing = boardPorts({ ensure: async () => ({ initialized: false }) })
    const missingController = createBoardController(missing.ports)
    await missingController.ensureAndRefresh()
    assert.deepEqual(missing.rec.toasts, [])
})

test("board controller refresh rejects a partial board when a later page fails", async () => {
    // Arrange
    const page = Array.from({ length: PAGE_SIZE }, (_, index) => task({ id: `T-${index}` }))
    const { ports, rec } = boardPorts({
        call: async (method, params) => {
            if (method !== "list") return method === "status" ? status() : {}
            if (params?.offset === 0) return page
            throw new Error("page down")
        },
    })
    const controller = createBoardController(ports)

    // Act
    await controller.refresh()

    // Assert
    assert.deepEqual(controller.state().tasks, [])
    assert.equal(controller.state().error, "page down")
    assert.equal(controller.state().loaded, false)
    assert.equal(controller.state().loading, false)
    assert.deepEqual(
        rec.calls.filter((item) => item.method === "list").map((item) => item.params?.offset),
        [0, PAGE_SIZE],
    )
    assert.deepEqual(rec.toasts, [])
})

test("contract: GUI and TUI project identical columns from the same authoritative board", async () => {
    // Arrange
    const store = boardStore(parityTasks())
    const sorts = defaultSortState().columns
    const tui = createBoardController(boardPorts({ call: store.call, sorts: () => sorts }).ports)
    const gui = activeGuiBoard(store.call)

    // Act
    await Promise.all([tui.refresh(), gui.controller.refresh("/repo")])

    // Assert
    const tuiState = tui.state()
    const guiState = gui.controller.state()
    assert.equal(guiState.status?.counts?.doing, 3)
    assert.equal(tuiState.status?.counts.doing, 3)
    assertProjectionParity(tuiState, guiState, sorts)
    assert.deepEqual(
        laneTasksFor(tuiState.tasks, "doing", "", sorts)
            .map((item) => item.id)
            .sort(),
        ["T-3001", "T-3002", "T-3003"],
    )
    assert.deepEqual(
        laneTasksFor(tuiState.tasks, "archived", "", sorts).map((item) => item.id),
        ["T-3999"],
    )
    assert.equal(laneCounts(tuiState.tasks).archived, 1)
})

test("contract: GUI and TUI project identical columns after status changes and silent refresh", async () => {
    // Arrange
    const store = boardStore(parityTasks())
    const sorts = defaultSortState().columns
    const tui = createBoardController(boardPorts({ call: store.call, sorts: () => sorts }).ports)
    const gui = activeGuiBoard(store.call)
    await Promise.all([tui.refresh(), gui.controller.refresh("/repo")])
    store.update((tasks) =>
        tasks.map((item) => {
            if (item.id === "T-3001") {
                return { ...item, status: "done", completed_at: epoch(4101), updated_at: epoch(4101) }
            }
            if (item.id === "T-3002") {
                return { ...item, status: "done", completed_at: epoch(4102), updated_at: epoch(4102) }
            }
            if (item.id === "T-1001") {
                return { ...item, status: "doing", started_at: epoch(4000), updated_at: epoch(4000) }
            }
            return item
        }),
    )
    const commandsBeforeSilentRefresh = [...gui.commands]

    // Act
    await Promise.all([tui.refresh(false, true), gui.controller.backgroundRefresh()])

    // Assert
    const tuiState = tui.state()
    const guiState = gui.controller.state()
    assert.deepEqual(gui.commands, commandsBeforeSilentRefresh)
    assert.equal(guiState.status?.counts?.doing, 2)
    assert.equal(tuiState.status?.counts.doing, 2)
    assertProjectionParity(tuiState, guiState, sorts)
    const doing = laneTasksFor(tuiState.tasks, "doing", "", sorts).map((item) => item.id)
    assert.deepEqual(doing, ["T-1001", "T-3003"])
    const done = laneTasksFor(tuiState.tasks, "done", "", sorts).map((item) => item.id)
    assert.equal(done.includes("T-3001"), true)
    assert.equal(done.includes("T-3002"), true)
    assert.equal(doing.includes("T-3001"), false)
})

test("board controller tick ticks with force and focuses the started loop", async () => {
    // Arrange
    const started = boardPorts({ tick: async () => ({ started: true, session: "loop" }) })
    const controller = createBoardController(started.ports)

    // Act
    await controller.tick()

    // Assert
    assert.deepEqual(started.rec.ticks, [{ force: true, parent: undefined }])
    assert.deepEqual(started.rec.focus, ["loop"])
    assert.deepEqual(started.rec.toasts[0], { message: "tick started", variant: "success" })
})

test("board controller tick navigates when focus fails", async () => {
    // Arrange
    const navigated = boardPorts({
        tick: async () => ({ started: true, session: "loop" }),
        focusResult: false,
    })

    // Act
    await createBoardController(navigated.ports).tick()

    // Assert
    assert.deepEqual(navigated.rec.navigate, ["loop"])
})

test("board controller tick reports an idle reason as a warning", async () => {
    // Arrange
    const idle = boardPorts({ tick: async () => ({ started: false, reason: "busy" }) })

    // Act
    await createBoardController(idle.ports).tick()

    // Assert
    assert.deepEqual(idle.rec.toasts[0], { message: "busy", variant: "warning" })
})

test("board controller tick falls back when the tick has no reason", async () => {
    // Arrange
    const quiet = boardPorts({ tick: async () => ({ started: false }) })

    // Act
    await createBoardController(quiet.ports).tick()

    // Assert
    assert.deepEqual(quiet.rec.toasts[0], { message: "tick was not started", variant: "warning" })
})

test("board controller tick skips focus when the started tick has no session", async () => {
    // Arrange
    const noSession = boardPorts({ tick: async () => ({ started: true }) })

    // Act
    await createBoardController(noSession.ports).tick()

    // Assert
    assert.deepEqual(noSession.rec.focus, [])
})

test("board controller tick reports a failure", async () => {
    // Arrange
    const failed = boardPorts({ tick: async () => Promise.reject(new Error("tick down")) })

    // Act
    await createBoardController(failed.ports).tick()

    // Assert
    assert.deepEqual(failed.rec.toasts[0], { message: "tick down", variant: "error" })
})

test("board controller togglePause picks pause or resume from status", async () => {
    const paused = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status({ paused: true }) : {}),
    })
    const pausedController = createBoardController(paused.ports)
    await pausedController.refresh()
    await pausedController.togglePause()
    assert.equal(paused.rec.resumes, 1)
    assert.equal(paused.rec.pauses, 0)
    assert.deepEqual(paused.rec.toasts[0], { message: "Fleet auto-ticks resumed.", variant: "success" })

    const running = boardPorts()
    const runningController = createBoardController(running.ports)
    await runningController.togglePause()
    assert.equal(running.rec.pauses, 1)
    assert.equal(running.rec.resumes, 0)
    assert.deepEqual(running.rec.toasts[0], { message: "Fleet auto-ticks paused.", variant: "warning" })

    const failed = boardPorts({
        resume: async () => Promise.reject(new Error("resume down")),
        call: async (method) => (method === "list" ? [] : method === "status" ? status({ paused: true }) : {}),
    })
    const failedController = createBoardController(failed.ports)
    await failedController.refresh()
    await failedController.togglePause()
    assert.equal(failed.rec.toasts.at(-1)?.message, "resume down")
})

test("board controller restartLoop passes the live session, toasts, and refreshes", async () => {
    // Arrange
    const harness = boardPorts({
        loop: async () => ({ paused: false, session: "S-old" }),
        currentSession: () => "S-parent",
    })
    const controller = createBoardController(harness.ports)
    await controller.refresh()
    const listsBefore = harness.rec.calls.filter((call) => call.method === "list").length

    // Act
    await controller.restartLoop()

    // Assert
    assert.deepEqual(harness.rec.restarts, [{ expectedSession: "S-old", parent: "S-parent" }])
    assert.deepEqual(harness.rec.toasts.at(-1), { message: "Fleet loop restarted.", variant: "success" })
    assert.ok(harness.rec.calls.filter((call) => call.method === "list").length > listsBefore)
})

test("board controller restartLoop reports a thrown rejection as an error toast", async () => {
    // Arrange
    const harness = boardPorts({ restartLoop: async () => Promise.reject(new Error("restart down")) })
    const controller = createBoardController(harness.ports)

    // Act
    await controller.restartLoop()

    // Assert
    assert.deepEqual(harness.rec.toasts.at(-1), {
        message: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
    assert.deepEqual(harness.rec.restarts, [{ parent: undefined }])
})

test("board controller restartLoop ignores a second click while one is in flight", async () => {
    // Arrange
    let release: (value: unknown) => void = () => {}
    const harness = boardPorts({ restartLoop: () => new Promise((resolve) => (release = resolve)) })
    const controller = createBoardController(harness.ports)
    const first = controller.restartLoop()

    // Act
    await controller.restartLoop()
    release({ ok: true, action: "already_replaced", session: "S-live" })
    await first

    // Assert
    assert.equal(harness.rec.restarts.length, 1)
    assert.deepEqual(harness.rec.toasts.at(-1), {
        message: "Fleet loop already replaced. Nothing was changed.",
        variant: "info",
    })
})

test("board controller opens task detail and keeps a trail", async () => {
    const ready = task({ id: "T-1", status: "ready", title: "One" })
    const doing = task({ id: "T-2", status: "doing", title: "Two" })
    const byId = new Map([
        ["T-1", ready],
        ["T-2", doing],
    ])
    const { ports } = boardPorts({
        call: async (method, params) => {
            if (method === "show") return byId.get(String(params?.id))
            if (method === "list") return [ready]
            if (method === "status") return status()
            return {}
        },
    })
    const controller = createBoardController(ports)
    await controller.refresh()
    await controller.openTask({ id: "T-1" })
    assert.equal(controller.state().detail?.id, "T-1")
    assert.equal(controller.state().lane, "ready")
    assert.equal(controller.state().selectedId, "T-1")

    await controller.openTask({ id: "T-2" })
    assert.deepEqual(
        controller.state().trail.map((item) => item.id),
        ["T-1"],
    )
    assert.equal(controller.state().detail?.id, "T-2")
    assert.equal(controller.state().lane, "ready")

    await controller.openTask({ id: "T-2" })
    assert.equal(controller.state().trail.length, 1)

    controller.closeDetail()
    assert.equal(controller.state().detail?.id, "T-1")
    assert.deepEqual(controller.state().trail, [])
    controller.closeDetail()
    assert.equal(controller.state().detail, null)

    controller.forgetDetail()
    assert.deepEqual(controller.state().trail, [])

    const failing = boardPorts({ call: async () => Promise.reject(new Error("show down")) })
    await createBoardController(failing.ports).openTask({ id: "T-1" })
    assert.equal(failing.rec.toasts[0].message, "show down")
})

test("board controller openFromColumn records archived lanes and errors", async () => {
    const archived = task({ id: "T-1", status: "done", archived_at: "2026-01-02T00:00:00Z" })
    const { ports } = boardPorts({ call: async () => archived })
    const controller = createBoardController(ports)
    await controller.openFromColumn(archived)
    assert.equal(controller.state().lane, "done")
    assert.equal(controller.state().detail?.id, "T-1")

    const plain = boardPorts({ call: async () => task({ id: "T-2", status: "blocked" }) })
    const plainController = createBoardController(plain.ports)
    await plainController.openFromColumn(task({ id: "T-2", status: "blocked" }))
    assert.equal(plainController.state().lane, "blocked")
})

test("board controller moves focus across lanes and tasks", async () => {
    const backlog = task({ id: "B", status: "backlog" })
    const ready = task({ id: "R", status: "ready" })
    const doing = task({ id: "D", status: "doing" })
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [backlog, ready, doing] : method === "status" ? status() : {}),
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    controller.setLane("all")
    controller.selectTask(null)
    controller.moveTask(1)
    assert.deepEqual(
        { lane: controller.state().lane, selectedId: controller.state().selectedId },
        { lane: "backlog", selectedId: "B" },
    )
    controller.setLane("all")
    controller.moveTask(1)
    assert.equal(controller.state().selectedId, "R")
    assert.equal(controller.state().lane, "ready")
    controller.setLane("all")
    controller.moveTask(-1)
    assert.equal(controller.state().selectedId, "B")
    controller.setLane("all")
    controller.moveTask(-1)
    assert.equal(controller.state().selectedId, "D")
    assert.equal(controller.state().lane, "doing")

    controller.setLane("review")
    controller.moveTask(1)
    assert.equal(controller.state().lane, "blocked")
    assert.equal(controller.state().selectedId, null)
    controller.moveTask(-1)
    assert.equal(controller.state().lane, "review")

    controller.setLane("ready")
    controller.selectTask("R")
    controller.moveTask(1)
    assert.equal(controller.state().selectedId, "R")
    controller.selectTask(null)
    controller.moveTask(-1)
    assert.equal(controller.state().selectedId, "R")

    controller.moveLane(1)
    assert.equal(controller.state().lane, "doing")
    controller.moveLane(-1)
    assert.equal(controller.state().lane, "ready")

    controller.focusLane("review")
    assert.equal(controller.state().selectedId, null)
    controller.focusLane("doing")
    assert.equal(controller.state().selectedId, "D")
    controller.focusLane("doing")
    assert.equal(controller.state().selectedId, "D")
})

test("board controller filters tasks without losing a valid selection", async () => {
    const ready = task({ id: "R", status: "ready", title: "Ready work" })
    const doing = task({ id: "D", status: "doing", title: "Doing work" })
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [ready, doing] : method === "status" ? status() : {}),
    })
    const controller = createBoardController(ports)
    await controller.refresh()
    controller.selectTask("D")
    controller.applyFilter("doing")
    assert.equal(controller.state().query, "doing")
    assert.equal(controller.state().selectedId, "D")
    controller.applyFilter("ready")
    assert.equal(controller.state().selectedId, "R")
    controller.applyFilter("nothing")
    assert.equal(controller.state().selectedId, null)
    controller.setLane("archived")
    controller.applyFilter("")
    assert.equal(controller.state().selectedId, null)
})

test("board controller exposes board and current task selection", async () => {
    const ready = task({ id: "R", status: "ready" })
    const doing = task({ id: "D", status: "doing" })
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [ready, doing] : method === "status" ? status() : {}),
    })
    const controller = createBoardController(ports)
    await controller.refresh()
    assert.equal(controller.currentTask()?.id, "R")
    assert.equal(controller.boardTask()?.id, "R")
    controller.selectTask("D")
    assert.equal(controller.currentTask()?.id, "D")
    controller.setLane("doing")
    assert.equal(controller.boardTask()?.id, "D")
    controller.setLane("blocked")
    assert.equal(controller.boardTask(), undefined)
})

test("board controller openLoop focuses the loop session", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports, rec } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        currentSession: () => "worker",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    controller.openLoop()

    // Assert
    assert.deepEqual(rec.focus, ["loop"])
})

test("board controller openLoop navigates when focusing the loop fails", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports, rec } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        focusResult: false,
        currentSession: () => "worker",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    controller.openLoop()

    // Assert
    assert.deepEqual(rec.navigate, ["loop"])
})

test("board controller orchestrator returns the loop parent for another session", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        currentSession: () => "worker",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    const orchestrator = controller.orchestrator()

    // Assert
    assert.equal(orchestrator, "orchestrator")
})

test("board controller openOrchestrator focuses the loop parent", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports, rec } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        currentSession: () => "worker",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    controller.openOrchestrator()

    // Assert
    assert.deepEqual(rec.focus, ["orchestrator"])
})

test("board controller openOrchestrator navigates when focusing the parent fails", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports, rec } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        focusResult: false,
        currentSession: () => "worker",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    controller.openOrchestrator()

    // Assert
    assert.deepEqual(rec.navigate, ["orchestrator"])
})

test("board controller orchestrator hides a parent that is the current session", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        currentSession: () => "orchestrator",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    const orchestrator = controller.orchestrator()

    // Assert
    assert.equal(orchestrator, undefined)
})

test("board controller openOrchestrator does nothing when the parent is the current session", async () => {
    // Arrange
    const loop: LoopInfo = { paused: false, session: "loop", parent: "orchestrator" }
    const { ports, rec } = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status() : {}),
        loop: async () => loop,
        currentSession: () => "orchestrator",
    })
    const controller = createBoardController(ports)
    await controller.refresh()

    // Act
    controller.openOrchestrator()

    // Assert
    assert.deepEqual(rec.focus, [])
})

test("board controller openLoop does nothing without a loop", () => {
    // Arrange
    const { ports, rec } = boardPorts()
    const controller = createBoardController(ports)

    // Act
    controller.openLoop()

    // Assert
    assert.deepEqual(rec.focus, [])
})

test("board controller openOrchestrator does nothing without a loop", () => {
    // Arrange
    const { ports, rec } = boardPorts()
    const controller = createBoardController(ports)

    // Act
    controller.openOrchestrator()

    // Assert
    assert.deepEqual(rec.focus, [])
})

test("board controller lane list is the board lanes without all", () => {
    assert.deepEqual(
        BOARD_LANES.map((item) => item.id),
        ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"],
    )
})

// Test kind: state-based unit test for the shared UI log record builders.
test("UI log builders normalize tokens into catalog-shaped records", () => {
    // Arrange
    const action = "Run Tick!"
    const view = "board"
    const operation = ""
    const code = "FAILED"

    // Act
    const records = [uiActionRecord(action), uiViewRecord(view), uiErrorRecord(operation, code), uiActionRecord("!!!")]

    // Assert
    assert.deepEqual(records, [
        { event: "ui.action.invoke", attrs: { action: "run_tick" } },
        { event: "ui.view.open", attrs: { view: "board" } },
        { event: "ui.error", attrs: { operation: "action", code: "failed" } },
        { event: "ui.action.invoke", attrs: { action: "action" } },
    ])
})

// Test kind: state-based unit test for the UI action logging wrapper preserving
// synchronous results without mutating the target.
test("withUiActionLogging emits before delegating without mutating the target", async () => {
    // Arrange
    const calls: string[] = []
    const target = {
        run: (value: number) => {
            calls.push(`run:${value}`)
            return value * 2
        },
        pause: async () => "paused",
        label: "original",
    }
    const emitted: string[] = []
    const wrapped = withUiActionLogging(target, { run: "run", pause: "pause", missing: "missing" }, (record) =>
        emitted.push(record.event === "ui.action.invoke" ? record.attrs.action : record.event),
    )

    // Act
    const result = wrapped.run(21)

    // Assert
    assert.equal(result, 42)
    assert.deepEqual(emitted, ["run"])
    assert.deepEqual(calls, ["run:21"])
    assert.equal(wrapped.label, "original")
    assert.equal("missing" in wrapped, false)
    assert.equal(Object.hasOwn(target, "run"), true)
})

// Test kind: state-based unit test for the action-logging wrapper preserving
// async action results.
test("withUiActionLogging preserves async results from wrapped actions", async () => {
    // Arrange
    const target = {
        pause: async () => "paused",
    }
    const emitted: string[] = []
    const wrapped = withUiActionLogging(target, { pause: "pause" }, (record) =>
        emitted.push(record.event === "ui.action.invoke" ? record.attrs.action : record.event),
    )

    // Act
    const paused = await wrapped.pause()

    // Assert
    assert.equal(paused, "paused")
    assert.deepEqual(emitted, ["pause"])
})

// Test kind: state-based unit test for the action-logging wrapper preserving
// thrown errors.
test("withUiActionLogging preserves thrown errors from the wrapped action", () => {
    // Arrange
    const target = {
        fail(): never {
            throw new Error("boom")
        },
    }
    const wrapped = withUiActionLogging(target, { fail: "fail" }, () => {})

    // Act
    const act = () => wrapped.fail()

    // Assert
    assert.throws(act, /boom/)
})

// Test kind: collaboration test between the UI action logging wrapper and the
// fleet action ports.
test("wrapped fleet actions emit one action record per invocation", async () => {
    // Arrange
    const actions = createFleetActions(actionPorts({ routeIsSession: false }).ports)
    const emitted: string[] = []
    const logged = withUiActionLogging(actions, { help: "help", init: "init" }, (record) => {
        if (record.event === "ui.action.invoke") emitted.push(record.attrs.action)
    })

    // Act
    await logged.help()

    // Assert
    assert.deepEqual(emitted, ["help"])
})

test("resume warns when the peak-hour schedule keeps auto-ticks paused", async () => {
    // Arrange
    const resumed = actionPorts({
        resume: async () => ({ paused: true, paused_reason: "peak hours (06:00-10:00 UTC)" }),
    })

    // Act
    await createFleetActions(resumed.ports).resume()

    // Assert
    assert.deepEqual(resumed.rec.toasts[0], {
        message: "Manual pause cleared. Auto-ticks remain paused: peak hours (06:00-10:00 UTC)",
        variant: "warning",
    })
})

test("board togglePause warns when the schedule keeps auto-ticks paused", async () => {
    // Arrange
    const paused = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status({ paused: true }) : {}),
        resume: async () => ({ paused: true }),
    })
    const controller = createBoardController(paused.ports)
    await controller.refresh()

    // Act
    await controller.togglePause()

    // Assert
    assert.deepEqual(paused.rec.toasts[0], {
        message: "Manual pause cleared. Auto-ticks remain paused.",
        variant: "warning",
    })
})

async function taggedController() {
    const tasks = [
        task({ id: "T-1", status: "ready", tags: ["ui", "core"] }),
        task({ id: "T-2", status: "ready", tags: ["ui"] }),
        task({ id: "T-3", status: "doing" }),
    ]
    const harness = boardPorts({
        call: async (method) => (method === "list" ? tasks : method === "status" ? status() : {}),
    })
    const controller = createBoardController(harness.ports)
    await controller.refresh()
    return { controller, rec: harness.rec }
}

test("a board-wide tag filter hides cards without the tags and moves the selection onto a visible card", async () => {
    const { controller } = await taggedController()
    controller.selectTask("T-3")

    controller.applyBoardTags(["core"])

    assert.equal(controller.state().selectedId, "T-1")
    assert.deepEqual(controller.state().tagFilters, { board: ["core"], lanes: {} })
})

test("board and lane tag filters combine with AND and clamp navigation to the matches", async () => {
    const { controller } = await taggedController()
    controller.applyBoardTags(["ui"])

    controller.applyLaneTags("ready", ["core"])
    controller.setLane("ready")
    controller.moveTask(1)

    assert.equal(controller.state().selectedId, "T-1")
    assert.equal(controller.boardTask()?.id, "T-1")
})

test("clearing a lane tag filter restores the lane cards", async () => {
    const { controller } = await taggedController()
    controller.applyLaneTags("ready", ["core"])

    controller.applyLaneTags("ready", [])
    controller.setLane("ready")
    controller.selectTask("T-2")

    assert.equal(controller.boardTask()?.id, "T-2")
    assert.deepEqual(controller.state().tagFilters.lanes, {})
})

test("changing a tag filter leaves the free-text query alone and issues no engine calls", async () => {
    const { controller, rec } = await taggedController()
    controller.applyFilter("T-")
    const before = rec.calls.length

    controller.applyBoardTags(["ui"])
    controller.applyLaneTags("doing", ["x"])

    assert.equal(controller.state().query, "T-")
    assert.equal(rec.calls.length, before)
})

test("fleet actions hide internal errors behind the public fallback", async () => {
    // Arrange
    const failed = actionPorts({
        call: async () => Promise.reject(new Error("session ses_abc123 at /Users/dev/project/.fleet/board.sqlite3")),
    })

    // Act
    await createFleetActions(failed.ports).init()

    // Assert
    assert.deepEqual(failed.rec.toasts[0], { message: "Check the Fleet log for details.", variant: "error" })
})

test("fleet actions hide internal tick reasons behind the generic notice", async () => {
    // Arrange
    const failed = actionPorts()
    failed.ports.tick = async () => ({ started: false, reason: "session ses_abc123 at /repo" })

    // Act
    await createFleetActions(failed.ports).run()

    // Assert
    assert.deepEqual(failed.rec.toasts[0], { message: "tick was not started", variant: "warning" })
})

test("board controller hides internal refresh errors in state", async () => {
    // Arrange
    const harness = boardPorts({
        ensure: async () => {
            throw new Error("SQLite locked at /Users/dev/project/.fleet/board.sqlite3 ses_abc123")
        },
    })
    const controller = createBoardController(harness.ports)

    // Act
    await controller.refresh(true)

    // Assert
    assert.equal(controller.state().error, "Check the Fleet log for details.")
})

test("board controller hides internal tick errors behind the public fallback", async () => {
    // Arrange
    const harness = boardPorts({
        tick: async () => {
            throw new Error("rpc failed for ses_abc123 at /Users/dev/project")
        },
    })

    // Act
    await createBoardController(harness.ports).tick()

    // Assert
    assert.deepEqual(harness.rec.toasts[0], { message: "Check the Fleet log for details.", variant: "error" })
})

test("board controller hides internal tick reasons behind the generic notice", async () => {
    // Arrange
    const harness = boardPorts({ tick: async () => ({ started: false, reason: "session ses_abc123 at /repo" }) })

    // Act
    await createBoardController(harness.ports).tick()

    // Assert
    assert.deepEqual(harness.rec.toasts[0], { message: "tick was not started", variant: "warning" })
})

test("board controller hides internal pause reasons from the resume notice", async () => {
    // Arrange
    const harness = boardPorts({
        call: async (method) => (method === "list" ? [] : method === "status" ? status({ paused: true }) : {}),
        resume: async () => ({ paused: true, paused_reason: "session ses_abc123 at /repo" }),
    })
    const controller = createBoardController(harness.ports)
    await controller.refresh()

    // Act
    await controller.togglePause()

    // Assert
    assert.deepEqual(harness.rec.toasts[0], {
        message: "Manual pause cleared. Auto-ticks remain paused.",
        variant: "warning",
    })
})

test("fleet glossary hides internal read errors in the alert", async () => {
    // Arrange
    const dialog = fakeDialog()
    const failed = actionPorts({
        dialog: dialog.port,
        call: async (method) => {
            if (method === "glossary") throw new Error("session ses_abc123 at /Users/dev/project")
            return {}
        },
    })

    // Act
    await createFleetActions(failed.ports).handleArgument("glossary")

    // Assert
    assert.equal(dialog.calls[0]?.kind, "alert")
    assert.equal(dialog.calls[0]?.options.message, "Glossary unavailable: Check the Fleet log for details.")
})

test("pause redacts an echoed session id when clearing the inbox fails", async () => {
    // Arrange
    const inboxFailure = actionPorts({
        pause: async () => ({ paused: true, session: "ses_loop_raw" }),
        inboxList: async () => Promise.reject(new Error("unknown session: ses_loop_raw")),
    })

    // Act
    await createFleetActions(inboxFailure.ports).pause()

    // Assert
    assert.match(inboxFailure.rec.logs[0], /cannot clear paused loop inbox: unknown session: /)
    assert.doesNotMatch(inboxFailure.rec.logs[0], /ses_loop_raw/)
})
