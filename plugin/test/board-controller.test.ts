import assert from "node:assert/strict"
import test from "node:test"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BoardControllerModule,
    type BoardControllerPorts,
    type BoardDialogAlert,
    type BoardDialogConfirm,
    type BoardDialogPrompt,
    type BoardDialogSelect,
    type BoardLoop,
    type BoardModelModule,
    type BoardRule,
    type BoardState,
    type BoardStatus,
    type BoardTask,
    type ShellModule,
} from "./support/psychoscript.ts"

// Collaboration tests through the owned board view/controller ports. All
// dependencies are narrow ports owned by the plugin; no host, store, or engine
// internals are touched. Each test follows Arrange-Act-Assert with one Act.

const model = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const shellModule = loadPsychoscript<ShellModule>(psychoscriptPath("shell.js"))
const controllerModule = loadPsychoscript<BoardControllerModule>(psychoscriptPath("board-controller.js"))

type HarnessOptions = {
    initialized?: boolean
    tasks?: BoardTask[]
    tasksResult?: unknown
    status?: BoardStatus | null
    loop?: BoardLoop | null
    rules?: BoardRule[]
    rulesResult?: unknown
    contextText?: string | null
    queryErrors?: Partial<Record<string, Error>>
    commandErrors?: Partial<Record<string, Error>>
    commandResults?: Record<string, unknown>
    ensureError?: Error
    tickError?: Error
    pauseError?: Error
    resumeError?: Error
    tickResult?: { started: boolean; session?: string; reason?: string }
    availability?: { narrow: boolean; hasShellTab: boolean }
    prompts?: Array<string | null | undefined>
    selects?: Array<string | null | undefined>
    confirms?: boolean[]
    showResult?: (id: string) => BoardTask | null
    initialStateOverrides?: Partial<BoardState>
}

type QueryCall = { root: string; method: string; params?: Record<string, unknown> }
type CommandCall = { root: string; method: string; params?: Record<string, unknown> }

function defaultTask(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "First task",
        status: "ready",
        priority: 2,
        size: "S",
        risk: "standard",
        ...overrides,
    }
}

function createBoardHarness(options: HarnessOptions = {}) {
    const tasks = options.tasks ?? [defaultTask()]
    const config = {
        initialized: options.initialized ?? true,
        tasks,
        tasksResult: options.tasksResult,
        status:
            options.status === undefined ? ({ paused: false, counts: { ready: 1 } } as BoardStatus) : options.status,
        loop:
            options.loop === undefined
                ? ({ session: "ses_child", running: true, parent: "ses_parent", ticks: 3 } as BoardLoop)
                : options.loop,
        rules: options.rules ?? [],
        rulesResult: options.rulesResult,
        contextText: options.contextText === undefined ? "context text" : options.contextText,
        queryErrors: options.queryErrors ?? {},
        commandErrors: options.commandErrors ?? {},
        commandResults: {
            add: { id: "T-0002" },
            rule_add: { id: "R-0002" },
            ...(options.commandResults ?? {}),
        } as Record<string, unknown>,
        ensureError: options.ensureError,
        tickError: options.tickError,
        pauseError: options.pauseError,
        resumeError: options.resumeError,
        tickResult: options.tickResult ?? { started: true, session: "ses_tick" },
        availability: options.availability ?? { narrow: false, hasShellTab: true },
        showResult: options.showResult ?? ((id: string) => tasks.find((task) => task.id === id) ?? null),
    }
    const promptQueue = [...(options.prompts ?? [])]
    const selectQueue = [...(options.selects ?? [])]
    const confirmQueue = [...(options.confirms ?? [])]
    const calls = {
        ensure: [] as string[],
        tick: [] as Array<{ root: string; options?: { force?: boolean; parent?: string } }>,
        pause: [] as string[],
        resume: [] as string[],
        query: [] as QueryCall[],
        command: [] as CommandCall[],
        notify: [] as Array<{ text: string; variant: string }>,
        prompts: [] as BoardDialogPrompt[],
        selects: [] as BoardDialogSelect[],
        confirms: [] as BoardDialogConfirm[],
        alerts: [] as BoardDialogAlert[],
        tabs: [] as string[],
        openSide: [] as Array<{ sessionId: string; directory: string }>,
        openPopup: [] as Array<{ sessionId: string; directory: string }>,
        closePopup: 0,
        availability: [] as string[],
        states: [] as BoardState[],
    }

    const bridge: BoardControllerPorts["bridge"] = {
        query: {
            async loop(_root) {
                if (config.queryErrors.loop) throw config.queryErrors.loop
                if (!config.loop) return null
                return {
                    paused: Boolean(config.loop.paused),
                    ticks: config.loop.ticks ?? 0,
                    session: config.loop.session,
                    running: config.loop.running,
                    parent: config.loop.parent,
                }
            },
            async call(root, method, params) {
                calls.query.push({ root, method, params })
                if (config.queryErrors[method]) throw config.queryErrors[method]
                if (method === "board_tasks") {
                    return { result: config.tasksResult === undefined ? config.tasks : config.tasksResult }
                }
                if (method === "status") return { result: config.status }
                if (method === "rules") {
                    return {
                        result: config.rulesResult === undefined ? { rules: config.rules } : config.rulesResult,
                    }
                }
                if (method === "show") {
                    const id = params?.id
                    return { result: config.showResult(typeof id === "string" ? id : "") }
                }
                if (method === "context") {
                    return { result: config.contextText === null ? {} : { text: config.contextText } }
                }
                return { result: {} }
            },
        },
        command: {
            async ensure(root) {
                calls.ensure.push(root)
                if (config.ensureError) throw config.ensureError
                return { initialized: config.initialized }
            },
            async tick(root, tickOptions) {
                calls.tick.push({ root, options: tickOptions })
                if (config.tickError) throw config.tickError
                return config.tickResult
            },
            async pause(root) {
                calls.pause.push(root)
                if (config.pauseError) throw config.pauseError
                return {}
            },
            async resume(root) {
                calls.resume.push(root)
                if (config.resumeError) throw config.resumeError
                return {}
            },
            async call(root, method, params) {
                calls.command.push({ root, method, params })
                if (config.commandErrors[method]) throw config.commandErrors[method]
                return { result: config.commandResults[method] ?? {} }
            },
        },
    }

    const ports: BoardControllerPorts = {
        shellFactory: shellModule.createShellController,
        model: {
            ...model,
            initialBoardState() {
                return { ...model.initialBoardState(), ...(options.initialStateOverrides ?? {}) }
            },
        },
        bridge,
        dialogs: {
            async prompt(prompt) {
                calls.prompts.push(prompt)
                const next = promptQueue.shift()
                return next === undefined ? null : next
            },
            async select(select) {
                calls.selects.push(select)
                const next = selectQueue.shift()
                return next === undefined ? null : next
            },
            async confirm(confirm) {
                calls.confirms.push(confirm)
                return confirmQueue.shift() ?? false
            },
            async alert(alert) {
                calls.alerts.push(alert)
            },
        },
        notify(text, variant) {
            calls.notify.push({ text, variant: variant ?? "default" })
        },
        tabs: {
            openSession(sessionId) {
                calls.tabs.push(sessionId)
            },
        },
        view: {
            openSide(data) {
                calls.openSide.push(data)
            },
            openPopup(data) {
                calls.openPopup.push(data)
            },
            closePopup() {
                calls.closePopup += 1
            },
        },
        surface: {
            availability(sessionId) {
                calls.availability.push(sessionId)
                return { ...config.availability }
            },
        },
        onChange(state) {
            calls.states.push(state)
        },
    }
    const controller = controllerModule.createBoardController(ports)
    return { controller, calls, config, bridge, ports }
}

async function readyHarness(options: HarnessOptions = {}) {
    const harness = createBoardHarness(options)
    await harness.controller.refresh("/repo")
    return harness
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

async function flush() {
    await new Promise<void>((resolve) => setImmediate(resolve))
}

test("createBoardController rejects undefined ports with a clear TypeError", () => {
    // Arrange
    const missingPorts = undefined as unknown as BoardControllerPorts

    // Act
    const create = () => controllerModule.createBoardController(missingPorts)

    // Assert
    assert.throws(create, /requires/)
})

test("createBoardController rejects incomplete ports with a clear TypeError", () => {
    // Arrange
    const partial = {} as BoardControllerPorts

    // Act
    const create = () => controllerModule.createBoardController(partial)

    // Assert
    assert.throws(create, /requires/)
})

test("controller exposes an idle read-only projection before any refresh", () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = harness.controller.state()

    // Assert
    assert.equal(state.phase, "idle")
    assert.equal(state.directory, "")
    assert.equal(state.loaded, false)
    assert.equal(state.tasks.length, 0)
    assert.equal(state.sort.sync, true)
    assert.equal(state.version, 0)
})

test("refresh reads workspace initialization and the board through query ports", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "ready")
    assert.equal(state.directory, "/repo")
    assert.equal(state.loaded, true)
    assert.equal(state.refreshing, false)
    assert.equal(state.tasks.length, 1)
    assert.equal(state.status?.counts?.ready, 1)
    assert.deepEqual(harness.calls.ensure, ["/repo"])
    assert.deepEqual(
        harness.calls.query.map((call) => call.method),
        ["board_tasks", "status"],
    )
    assert.deepEqual(harness.calls.query[0]?.params, {})
    assert.equal(harness.calls.states.length > 0, true)
    assert.equal(harness.calls.states.at(-1)?.version, harness.controller.state().version)
})

test("refresh with no workspace reports the shell error without querying the board", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.refresh("   ")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "no workspace folder is available")
    assert.equal(state.refreshing, false)
    assert.equal(state.loaded, false)
    assert.deepEqual(harness.calls.ensure, [])
    assert.equal(harness.calls.query.length, 0)
})

test("refresh in an uninitialized workspace marks the board missing without board queries", async () => {
    // Arrange
    const harness = createBoardHarness({ initialized: false })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.equal(state.loaded, false)
    assert.equal(state.initialized, false)
    assert.equal(harness.calls.query.length, 0)
})

test("refresh recognizes a missing-board RPC error as the uninitialized state", async () => {
    // Arrange
    const harness = createBoardHarness({ queryErrors: { board_tasks: new Error("board not found") } })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.equal(state.error, "")
    assert.equal(state.loaded, false)
    assert.equal(state.refreshing, false)
})

test("refresh surfaces a general board load failure and keeps the error readable", async () => {
    // Arrange
    const harness = createBoardHarness({ queryErrors: { board_tasks: new Error("connection refused") } })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, false)
    assert.equal(state.error, "connection refused")
    assert.equal(state.loaded, false)
    assert.equal(state.refreshing, false)
})

test("refresh normalizes a non-array task result and null status", async () => {
    // Arrange
    const harness = createBoardHarness({ tasksResult: { unexpected: true }, status: null })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.deepEqual(state.tasks, [])
    assert.equal(state.status, null)
    assert.equal(state.loaded, true)
})

test("overlapping refreshes ignore an older shell refresh result", async () => {
    // Arrange
    const harness = createBoardHarness()
    const firstEnsure = deferred<{ initialized: boolean }>()
    const originalEnsure = harness.bridge.command.ensure.bind(harness.bridge.command)
    let ensureCount = 0
    harness.bridge.command.ensure = (root) => {
        ensureCount += 1
        return ensureCount === 1 ? firstEnsure.promise : originalEnsure(root)
    }

    // Act
    const older = harness.controller.refresh("/older")
    const newer = harness.controller.refresh("/newer")
    await flush()
    firstEnsure.resolve({ initialized: true })
    await Promise.all([older, newer])

    // Assert
    assert.equal(harness.controller.state().directory, "/newer")
})

test("overlapping board loads ignore a stale successful response", async () => {
    // Arrange
    const harness = createBoardHarness()
    await harness.controller.refresh("/repo")
    const firstTasks = deferred<{ result: unknown }>()
    const secondTasks = deferred<{ result: unknown }>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    let taskCalls = 0
    harness.bridge.query.call = (root, method, params) => {
        if (method === "board_tasks") {
            taskCalls += 1
            return taskCalls === 1 ? firstTasks.promise : secondTasks.promise
        }
        return originalCall(root, method, params)
    }

    // Act
    const first = harness.controller.refresh("/repo")
    await flush()
    const second = harness.controller.refresh("/repo")
    await flush()
    secondTasks.resolve({ result: [defaultTask({ id: "T-0002", title: "New" })] })
    await second
    firstTasks.resolve({ result: [defaultTask({ id: "T-0001", title: "Old" })] })
    await first

    // Assert
    assert.equal(harness.controller.state().tasks[0]?.id, "T-0002")
})

test("overlapping board loads ignore a stale rejected response", async () => {
    // Arrange
    const harness = createBoardHarness()
    await harness.controller.refresh("/repo")
    const firstTasks = deferred<{ result: unknown }>()
    const secondTasks = deferred<{ result: unknown }>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    let taskCalls = 0
    harness.bridge.query.call = (root, method, params) => {
        if (method === "board_tasks") {
            taskCalls += 1
            return taskCalls === 1 ? firstTasks.promise : secondTasks.promise
        }
        return originalCall(root, method, params)
    }

    // Act
    const first = harness.controller.refresh("/repo")
    await flush()
    const second = harness.controller.refresh("/repo")
    await flush()
    secondTasks.resolve({ result: [] })
    await second
    firstTasks.reject(new Error("stale failure"))
    await first

    // Assert
    assert.equal(harness.controller.state().error, "")
})

test("focus records the routed session and refreshes its directory", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.focus({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.sessionId, "ses_1")
    assert.equal(state.directory, "/repo")
    assert.equal(state.loaded, true)
})

test("focus with no routed session refreshes empty and reports no workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.focus(null)

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "no workspace folder is available")
})

test("runTick requires a ready workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.runTick()

    // Assert
    assert.equal(state.directory, "")
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.tick.length, 0)
})

test("runTick forces a tick through the command port and reloads the board", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true } }])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "tick started (ses_tick)",
        variant: "default",
    })
    assert.equal(state.loaded, true)
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("runTick reports a tick failure and does not reload the board", async () => {
    // Arrange
    const harness = await readyHarness({ tickError: new Error("tick denied") })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "tick denied", variant: "error" })
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 1)
})

test("runTick surfaces a not-started reason as a default notice", async () => {
    // Arrange
    const harness = await readyHarness({ tickResult: { started: false, reason: "busy" } })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "busy", variant: "default" })
})

test("pauseFleet requires a ready workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.pauseFleet()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.pause.length, 0)
})

test("pauseFleet pauses ticks and reloads board state", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.pauseFleet()

    // Assert
    assert.deepEqual(harness.calls.pause, ["/repo"])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Auto ticks paused.", variant: "success" })
    assert.equal(state.loaded, true)
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("pauseFleet reports a shell failure", async () => {
    // Arrange
    const harness = await readyHarness({ pauseError: new Error("pause denied") })

    // Act
    await harness.controller.pauseFleet()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "pause denied", variant: "error" })
})

test("resumeFleet resumes ticks through the command port", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    await harness.controller.resumeFleet()

    // Assert
    assert.deepEqual(harness.calls.resume, ["/repo"])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Auto ticks resumed.", variant: "success" })
})

test("togglePause pauses when the board is running", async () => {
    // Arrange
    const harness = await readyHarness({ status: { paused: false } })

    // Act
    await harness.controller.togglePause()

    // Assert
    assert.equal(harness.calls.pause.length, 1)
    assert.equal(harness.calls.resume.length, 0)
})

test("togglePause resumes when the board is paused", async () => {
    // Arrange
    const harness = await readyHarness({ status: { paused: true } })

    // Act
    await harness.controller.togglePause()

    // Assert
    assert.equal(harness.calls.resume.length, 1)
    assert.equal(harness.calls.pause.length, 0)
})

test("add requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.add()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.prompts.length, 0)
})

test("add returns when the title prompt is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: [null] })

    // Act
    await harness.controller.add()

    // Assert
    assert.equal(harness.calls.prompts.length, 1)
    assert.equal(harness.calls.command.filter((call) => call.method === "add").length, 0)
})

test("add rejects a blank title", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["   "] })

    // Act
    await harness.controller.add()

    // Assert
    assert.equal(harness.calls.prompts.length, 1)
    assert.equal(harness.calls.command.filter((call) => call.method === "add").length, 0)
})

test("add creates a task through the command port with acceptance criteria", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["New task", "Must work"] })

    // Act
    const state = await harness.controller.add()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "add",
        params: { title: "New task", acceptance: "Must work", ready: true },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0002 created.", variant: "success" })
    assert.equal(state.loaded, true)
})

test("add handles a cancelled acceptance prompt and a missing created id", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Solo task", undefined],
        commandResults: { add: null },
    })

    // Act
    await harness.controller.add()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, {
        title: "Solo task",
        acceptance: "",
        ready: false,
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Task created.", variant: "success" })
})

test("add reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["New task", ""],
        commandErrors: { add: new Error("add failed") },
    })

    // Act
    await harness.controller.add()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "add failed", variant: "error" })
})

test("search requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.search()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.prompts.length, 0)
})

test("search keeps the current filter when the prompt is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: [null], initialStateOverrides: { filter: "existing" } })

    // Act
    const state = await harness.controller.search()

    // Assert
    assert.equal(harness.calls.prompts.at(-1)?.initial, "existing")
    assert.equal(state.filter, "existing")
})

test("search applies a typed filter in the read-model projection", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["worker"] })

    // Act
    const state = await harness.controller.search()

    // Assert
    assert.equal(state.filter, "worker")
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 1)
})

test("setFilter clears the filter for non-string values", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { filter: "worker" } })

    // Act
    const state = harness.controller.setFilter(42)

    // Assert
    assert.equal(state.filter, "")
})

test("clearFilter resets the read-model filter", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { filter: "worker" } })

    // Act
    const state = harness.controller.clearFilter()

    // Assert
    assert.equal(state.filter, "")
})

test("chooseSort reads the current column sort and keeps state when cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    const state = await harness.controller.chooseSort("ready")

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.value, "updated")
    assert.deepEqual(state.sort, harness.controller.state().sort)
})

test("chooseSort applies a column sort choice through the shared projection", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["priority"] })

    // Act
    const state = await harness.controller.chooseSort("ready")

    // Assert
    assert.equal(state.sort.active?.key, "priority")
    assert.equal(state.sort.active?.direction, "asc")
    assert.equal(state.sort.columns.ready?.key, "priority")
})

test("chooseSort supports a column with no active sort", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["title"],
        initialStateOverrides: { sort: { sync: true, active: undefined, columns: {} } },
    })

    // Act
    const state = await harness.controller.chooseSort("ready")

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.value, "default")
    assert.equal(state.sort.active?.key, "title")
})

test("flipSort toggles the active column direction without touching persistence", async () => {
    // Arrange
    const harness = await readyHarness()
    const beforeCommands = harness.calls.command.length

    // Act
    const state = harness.controller.flipSort("ready")

    // Assert
    assert.equal(state.sort.columns.ready?.direction, "asc")
    assert.equal(harness.calls.command.length, beforeCommands)
})

test("toggleSync turns synchronization off while preserving column sorts", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = harness.controller.toggleSync()

    // Assert
    assert.equal(state.sort.sync, false)
    assert.equal(state.sort.columns.ready?.key, "updated")
})

test("toggleSync turns synchronization back on and restores the active sort", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sort: { ...model.defaultSortState(), sync: false } },
    })

    // Act
    const state = harness.controller.toggleSync()

    // Assert
    assert.equal(state.sort.sync, true)
    assert.equal(state.sort.columns.ready?.direction, "desc")
})

test("refreshRules without a workspace reports an inline error", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.refreshRules()

    // Assert
    assert.equal(state.rules.error, "no workspace folder is available")
    assert.equal(state.rules.loading, false)
    assert.equal(harness.calls.query.length, 0)
})

test("openRules loads project rules through the query port", async () => {
    // Arrange
    const harness = await readyHarness({
        rules: [{ id: "R-0001", title: "Rule one", severity: "must", kind: "policy", text: "Always test." }],
    })

    // Act
    const state = await harness.controller.openRules()

    // Assert
    assert.equal(state.rules.open, true)
    assert.equal(state.rules.loading, false)
    assert.equal(state.rules.rules.length, 1)
    assert.deepEqual(harness.calls.query.at(-1), {
        root: "/repo",
        method: "rules",
        params: { include_inactive: false },
    })
})

test("refreshRules normalizes a non-array rules payload", async () => {
    // Arrange
    const harness = await readyHarness({ rulesResult: { rules: "broken" } })

    // Act
    const state = await harness.controller.refreshRules()

    // Assert
    assert.deepEqual(state.rules.rules, [])
    assert.equal(state.rules.error, "")
})

test("refreshRules handles a null rules result", async () => {
    // Arrange
    const harness = await readyHarness({ rulesResult: null })

    // Act
    const state = await harness.controller.refreshRules()

    // Assert
    assert.deepEqual(state.rules.rules, [])
})

test("refreshRules reports query failures inline", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { rules: new Error("rules unavailable") } })

    // Act
    const state = await harness.controller.refreshRules()

    // Assert
    assert.equal(state.rules.error, "rules unavailable")
    assert.equal(state.rules.loading, false)
})

test("closeRules hides the rules projection", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { rules: { open: true, rules: [], loading: false, error: "" } },
    })

    // Act
    const state = harness.controller.closeRules()

    // Assert
    assert.equal(state.rules.open, false)
})

test("addRule requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.addRule()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("addRule returns when the title prompt is not a string", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: [null] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.prompts.length, 1)
})

test("addRule returns when the title prompt is blank", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["  "] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_add").length, 0)
})

test("addRule returns when the text prompt is not a string", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["Rule", null] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_add").length, 0)
})

test("addRule returns when the text prompt is blank", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["Rule", "  "] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_add").length, 0)
})

test("addRule returns when severity selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["Rule", "Must do"], selects: [null] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_add").length, 0)
})

test("addRule returns when kind selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["Rule", "Must do"], selects: ["must", null] })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_add").length, 0)
})

test("addRule creates a rule with an automated check through the command port", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Rule title", "Rule text", "src/**", "npm test"],
        selects: ["must", "requirement"],
        rules: [{ id: "R-0002", title: "Rule title" }],
    })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_add",
        params: {
            title: "Rule title",
            text: "Rule text",
            severity: "must",
            kind: "requirement",
            scope: "src/**",
            check: "npm test",
            enforcement: "command",
            source: "user",
        },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "R-0002 remembered.", variant: "success" })
    assert.equal(harness.calls.query.at(-1)?.method, "rules")
})

test("addRule supports optional blank scope and check fields without an id response", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Rule title", "Rule text", undefined, "   "],
        selects: ["should", "policy"],
        commandResults: { rule_add: null },
    })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, {
        title: "Rule title",
        text: "Rule text",
        severity: "should",
        kind: "policy",
        scope: "",
        check: undefined,
        enforcement: "review",
        source: "user",
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Rule remembered.", variant: "success" })
})

test("addRule treats a missing check prompt answer as a review-only rule", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Rule title", "Rule text", "src/**"],
        selects: ["must", "requirement"],
    })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.equal(harness.calls.command.at(-1)?.params?.check, undefined)
    assert.equal(harness.calls.command.at(-1)?.params?.enforcement, "review")
    assert.equal(harness.calls.command.at(-1)?.params?.scope, "src/**")
})

test("addRule reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Rule", "Text", "", ""],
        selects: ["must", "requirement"],
        commandErrors: { rule_add: new Error("rule add failed") },
    })

    // Act
    await harness.controller.addRule()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "rule add failed", variant: "error" })
})

test("archiveRule requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.archiveRule({ id: "R-0001", title: "Rule" })

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("archiveRule returns when confirmation is declined", async () => {
    // Arrange
    const harness = await readyHarness({ confirms: [false] })

    // Act
    await harness.controller.archiveRule({ id: "R-0001", title: "Rule" })

    // Assert
    assert.equal(harness.calls.command.filter((call) => call.method === "rule_archive").length, 0)
    assert.deepEqual(harness.calls.confirms[0], {
        title: "Archive R-0001?",
        body: "Rule",
        confirmLabel: "Archive",
        destructive: true,
    })
})

test("archiveRule archives through the command port and refreshes rules", async () => {
    // Arrange
    const harness = await readyHarness({ confirms: [true] })

    // Act
    await harness.controller.archiveRule({ id: "R-0001", title: "Rule" })

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_archive",
        params: { id: "R-0001" },
    })
    assert.equal(harness.calls.query.at(-1)?.method, "rules")
    assert.deepEqual(harness.calls.notify.at(-1), { text: "R-0001 archived.", variant: "success" })
})

test("archiveRule reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        confirms: [true],
        commandErrors: { rule_archive: new Error("archive failed") },
    })

    // Act
    await harness.controller.archiveRule({ id: "R-0001", title: "Rule" })

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "archive failed", variant: "error" })
})

test("openTask without a workspace records an inline detail error", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(state.detail.error, "no workspace folder is available")
    assert.equal(state.detail.loading, false)
})

test("openTask reads the task detail through the show query port", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.deepEqual(harness.calls.query.at(-1), {
        root: "/repo",
        method: "show",
        params: { id: "T-0001", reviews: true },
    })
    assert.equal(state.detail.task?.id, "T-0001")
    assert.equal(state.detail.loading, false)
    assert.equal(state.detail.error, "")
})

test("openTask treats a missing show result as no task detail", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.openTask("T-0404")

    // Assert
    assert.equal(state.detail.task, null)
    assert.equal(state.detail.error, "")
})

test("openTask records show query failures inline", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { show: new Error("task unavailable") } })

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.equal(state.detail.error, "task unavailable")
    assert.equal(state.detail.loading, false)
})

test("closing detail while a show query is pending ignores its stale success", async () => {
    // Arrange
    const harness = await readyHarness()
    const pending = deferred<unknown>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    harness.bridge.query.call = (root, method, params) =>
        method === "show" ? pending.promise : originalCall(root, method, params)

    // Act
    const opening = harness.controller.openTask("T-0001")
    harness.controller.closeDetail()
    pending.resolve({ result: defaultTask() })
    await opening

    // Assert
    assert.equal(harness.controller.state().detail.id, "")
    assert.equal(harness.controller.state().detail.task, null)
})

test("closing detail while a show query is pending ignores its stale failure", async () => {
    // Arrange
    const harness = await readyHarness()
    const pending = deferred<unknown>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    harness.bridge.query.call = (root, method, params) =>
        method === "show" ? pending.promise : originalCall(root, method, params)

    // Act
    const opening = harness.controller.openTask("T-0001")
    harness.controller.closeDetail()
    pending.reject(new Error("late failure"))
    await opening

    // Assert
    assert.equal(harness.controller.state().detail.error, "")
})

test("openLinkedTask ignores an empty id", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.openLinkedTask("")

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("openLinkedTask ignores the task that is already open", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0001", task: null, history: [], loading: false, error: "" },
        },
    })

    // Act
    await harness.controller.openLinkedTask("T-0001")

    // Assert
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("openLinkedTask from no detail keeps an empty history", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.openLinkedTask("T-0002")

    // Assert
    assert.equal(state.detail.id, "T-0002")
    assert.deepEqual(state.detail.history, [])
})

test("openLinkedTask appends the current task to the history trail", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0001", task: null, history: [], loading: false, error: "" },
        },
    })

    // Act
    const state = await harness.controller.openLinkedTask("T-0002")

    // Assert
    assert.deepEqual(state.detail.history, ["T-0001"])
    assert.equal(state.detail.id, "T-0002")
})

test("backDetail without history is a no-op", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.backDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("backDetail returns to the previous task in the history", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0002", task: null, history: ["T-0001"], loading: false, error: "" },
        },
    })

    // Act
    const state = await harness.controller.backDetail()

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.deepEqual(state.detail.history, [])
})

test("jumpDetail ignores the link to the task already open", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0001", task: null, history: [], loading: false, error: "" },
        },
    })

    // Act
    const state = await harness.controller.jumpDetail("T-0001", 0)

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("jumpDetail trims the history to the selected trail entry", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0002", task: null, history: ["T-0001"], loading: false, error: "" },
        },
    })

    // Act
    const state = await harness.controller.jumpDetail("T-0001", 0)

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.deepEqual(state.detail.history, [])
})

test("refreshDetail without an open task is a no-op", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    const state = await harness.controller.refreshDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("refreshDetail reloads the open task with its history intact", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0002", task: null, history: ["T-0001"], loading: false, error: "" },
        },
    })

    // Act
    const state = await harness.controller.refreshDetail()

    // Assert
    assert.equal(state.detail.id, "T-0002")
    assert.deepEqual(state.detail.history, ["T-0001"])
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 1)
})

test("closeDetail clears the open task and history", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            detail: { id: "T-0001", task: defaultTask(), history: ["T-0000"], loading: false, error: "" },
        },
    })

    // Act
    const state = harness.controller.closeDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(state.detail.task, null)
    assert.deepEqual(state.detail.history, [])
})

test("taskActions requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("taskActions reports when there are no tasks to act on", async () => {
    // Arrange
    const harness = await readyHarness({ tasks: [], tasksResult: [] })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No tasks", variant: "default" })
})

test("taskActions keeps state when task selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    const state = await harness.controller.taskActions()

    // Assert
    assert.equal(harness.calls.selects.length, 1)
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions keeps state when the action selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(harness.calls.selects.length, 1)
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions opens the selected task detail with a preset task id", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["open"] })

    // Act
    const state = await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(state.detail.task?.id, "T-0001")
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions selects a task when none is open and runs a simple command", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["T-0001", "retry"] })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "retry",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "retry sent.", variant: "success" })
})

test("taskActions uses the open detail task and refreshes that detail after a command", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["claim"],
        initialStateOverrides: {
            detail: { id: "T-0001", task: null, history: [], loading: false, error: "" },
        },
    })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001" })
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 1)
})

test("taskActions block prompt cancellation returns without a command", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["block"], prompts: [null] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions block rejects a blank reason", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["block"], prompts: ["   "] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions block sends the trimmed reason through the command port", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["block"], prompts: ["  waiting on build  "] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "block",
        params: { id: "T-0001", reason: "waiting on build" },
    })
    assert.equal(harness.calls.prompts.at(-1)?.title, "Block reason")
})

test("taskActions cancel sends the trimmed reason through the command port", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["cancel"], prompts: ["obsolete"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "cancel",
        params: { id: "T-0001", reason: "obsolete" },
    })
    assert.equal(harness.calls.prompts.at(-1)?.title, "Cancel reason")
})

test("taskActions reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["unblock"],
        commandErrors: { unblock: new Error("unblock failed") },
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "unblock failed", variant: "error" })
})

test("context requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("context shows the repository context in an alert", async () => {
    // Arrange
    const harness = await readyHarness({ contextText: "branch main · clean" })

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.query.at(-1), { root: "/repo", method: "context", params: {} })
    assert.deepEqual(harness.calls.alerts, [{ title: "Repository context", body: "branch main · clean" }])
})

test("context falls back to a placeholder when no context text is returned", async () => {
    // Arrange
    const harness = await readyHarness({ contextText: null })

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Repository context", body: "No context." }])
})

test("context reports query failures as a toast", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { context: new Error("context failed") } })

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "context failed", variant: "error" })
})

test("fleetActions returns when the action selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    const state = await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.selects.length, 1)
    assert.equal(state.rules.open, false)
})

test("fleetActions opens repository context", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["context"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.title, "Repository context")
})

test("fleetActions opens the loop session", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["loop"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_child"])
})

test("fleetActions opens the project rules panel", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["rules"] })

    // Act
    const state = await harness.controller.fleetActions()

    // Assert
    assert.equal(state.rules.open, true)
})

test("openLoop reports when no loop session exists", async () => {
    // Arrange
    const harness = await readyHarness({ loop: null })

    // Act
    harness.controller.openLoop()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No Fleet loop yet. Run a tick first.", variant: "default" })
    assert.deepEqual(harness.calls.tabs, [])
})

test("openLoop opens the loop session tab", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    harness.controller.openLoop()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_child"])
})

test("openCoordinator reports when no coordinator session exists", async () => {
    // Arrange
    const harness = await readyHarness({ loop: { session: "ses_child" } })

    // Act
    harness.controller.openCoordinator()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No coordinator session.", variant: "default" })
})

test("openCoordinator treats the coordinator's own session as no parent link", async () => {
    // Arrange
    const harness = await readyHarness({
        loop: { session: "ses_child", parent: "ses_child" },
        initialStateOverrides: { sessionId: "ses_child" },
    })

    // Act
    harness.controller.openCoordinator()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No coordinator session.", variant: "default" })
})

test("openCoordinator falls back to the shell loop after a failed board load", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { board_tasks: new Error("connection refused") } })

    // Act
    harness.controller.openCoordinator()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_parent"])
})

test("openCoordinator opens the parent session tab", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    harness.controller.openCoordinator()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_parent"])
})

test("openView opens the side panel when the layout supports a shell tab", async () => {
    // Arrange
    const harness = createBoardHarness({ availability: { narrow: false, hasShellTab: true } })

    // Act
    const state = await harness.controller.openView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "side")
    assert.equal(state.sessionId, "ses_1")
    assert.deepEqual(harness.calls.openSide, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.openPopup, [])
    assert.deepEqual(harness.calls.availability, ["ses_1"])
})

test("openView falls back to the popup in a narrow layout", async () => {
    // Arrange
    const harness = createBoardHarness({ availability: { narrow: true, hasShellTab: true } })

    // Act
    const state = await harness.controller.openView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.openSide, [])
})

test("openView falls back to the popup when the session has no shell tab", async () => {
    // Arrange
    const harness = createBoardHarness({ availability: { narrow: false, hasShellTab: false } })

    // Act
    await harness.controller.openView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
})

test("openView preserves a popup preference when the layout supports a side panel", async () => {
    // Arrange
    const harness = await readyHarness({
        availability: { narrow: false, hasShellTab: true },
        initialStateOverrides: { viewMode: "popup" },
    })

    // Act
    const state = await harness.controller.openView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.equal(harness.calls.openPopup.length, 1)
    assert.equal(harness.calls.openSide.length, 0)
})

test("switchView with no session asks the user to open one first", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = harness.controller.switchView(null)

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "Open a session first.", variant: "default" }])
    assert.equal(state.viewMode, "side")
})

test("switchView with a session lacking a directory asks the user to open one first", () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    harness.controller.switchView({ id: "ses_1", directory: "" })

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "Open a session first.", variant: "default" }])
})

test("switchView forces the popup in a narrow layout", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: true, hasShellTab: true } })

    // Act
    const state = harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "This layout opens the Fleet board as a popup.",
        variant: "default",
    })
})

test("switchView forces the popup when the session has no shell tab", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: false, hasShellTab: false } })

    // Act
    harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(harness.calls.openPopup.length, 1)
    assert.equal(harness.calls.openSide.length, 0)
})

test("switchView toggles from the side panel to the popup", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: false, hasShellTab: true } })

    // Act
    const state = harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Fleet board opens as a popup.", variant: "default" })
})

test("switchView toggles from the popup back to the side panel", async () => {
    // Arrange
    const harness = await readyHarness({
        availability: { narrow: false, hasShellTab: true },
        initialStateOverrides: { viewMode: "popup" },
    })

    // Act
    const state = harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "side")
    assert.equal(harness.calls.closePopup, 1)
    assert.deepEqual(harness.calls.openSide, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Fleet board opens in the side panel.",
        variant: "default",
    })
})
