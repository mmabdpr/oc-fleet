import assert from "node:assert/strict"
import test from "node:test"
import {
    loadPsychoscript,
    psychoscriptPath,
    type BoardControllerModule,
    type BoardControllerPorts,
    type BoardGlossaryTerm,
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

type RestartReply = {
    ok?: boolean
    action?: string
    session?: string
    previous_session?: string
    paused?: boolean
    retirement_failed?: boolean
    error?: string
    next_step?: string
}

type HarnessOptions = {
    initialized?: boolean
    tasks?: BoardTask[]
    tasksResult?: unknown
    status?: BoardStatus | null
    loop?: BoardLoop | null
    restartError?: Error
    restartGate?: Promise<void>
    restartResult?: RestartReply
    rules?: BoardRule[]
    rulesResult?: unknown
    glossary?: BoardGlossaryTerm[]
    glossaryResult?: unknown
    contextText?: string | null
    queryResults?: Record<string, unknown>
    queryErrors?: Partial<Record<string, Error>>
    commandErrors?: Partial<Record<string, Error>>
    commandResults?: Record<string, unknown>
    ensureError?: Error
    tickError?: Error
    pauseError?: Error
    resumeError?: Error
    resumeResult?: unknown
    tickGate?: Promise<void>
    pauseGate?: Promise<void>
    resumeGate?: Promise<void>
    tickResult?: { started: boolean; session?: string; reason?: string }
    availability?: { narrow: boolean; hasShellTab: boolean }
    panelOpen?: boolean
    prompts?: Array<string | null | undefined>
    selects?: Array<string | null | undefined>
    confirms?: boolean[]
    confirmError?: Error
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
        attempts: 1,
        touches: ["plugin/gui"],
        review_count: 1,
        verify_required: false,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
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
        restartError: options.restartError,
        restartGate: options.restartGate,
        confirmError: options.confirmError,
        restartResult: options.restartResult ?? {
            ok: true,
            action: "restarted",
            session: "ses_restart",
            previous_session: "ses_child",
        },
        rules: options.rules ?? [],
        rulesResult: options.rulesResult,
        glossary: options.glossary ?? [],
        glossaryResult: options.glossaryResult,
        contextText: options.contextText === undefined ? "context text" : options.contextText,
        queryResults: options.queryResults ?? {},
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
        resumeResult: options.resumeResult ?? {},
        tickGate: options.tickGate,
        pauseGate: options.pauseGate,
        resumeGate: options.resumeGate,
        tickResult: options.tickResult ?? { started: true, session: "ses_tick" },
        availability: options.availability ?? { narrow: false, hasShellTab: true },
        panelOpen: options.panelOpen ?? false,
        showResult: options.showResult ?? ((id: string) => tasks.find((task) => task.id === id) ?? null),
    }
    const promptQueue = [...(options.prompts ?? [])]
    const selectQueue = [...(options.selects ?? [])]
    const confirmQueue = [...(options.confirms ?? [])]
    const calls = {
        ensure: [] as string[],
        tick: [] as Array<{ root: string; options?: { force?: boolean; parent?: string } }>,
        restartLoop: [] as Array<{ root: string; options?: { expectedSession?: string; parent?: string } }>,
        pause: [] as string[],
        resume: [] as string[],
        query: [] as QueryCall[],
        loop: [] as string[],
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
        taskDialogOpen: [] as Array<{ sessionId: string; directory: string }>,
        taskDialogClose: 0,
        availability: [] as string[],
        states: [] as BoardState[],
    }

    const bridge: BoardControllerPorts["bridge"] = {
        query: {
            async loop(root) {
                calls.loop.push(root)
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
                if (method === "glossary") {
                    return {
                        result:
                            config.glossaryResult === undefined ? { terms: config.glossary } : config.glossaryResult,
                    }
                }
                if (method === "show") {
                    const id = params?.id
                    return { result: config.showResult(typeof id === "string" ? id : "") }
                }
                if (method === "context") {
                    return { result: config.contextText === null ? {} : { text: config.contextText } }
                }
                if (Object.prototype.hasOwnProperty.call(config.queryResults, method)) {
                    return { result: config.queryResults[method] }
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
                if (config.tickGate) await config.tickGate
                if (config.tickError) throw config.tickError
                return config.tickResult
            },
            async restartLoop(root, restartOptions) {
                calls.restartLoop.push({ root, options: restartOptions })
                if (config.restartGate) await config.restartGate
                if (config.restartError) throw config.restartError
                if (config.restartResult.action === "restarted" && config.restartResult.session) {
                    config.loop = {
                        ...(config.loop ?? { ticks: 0 }),
                        session: config.restartResult.session,
                        running: true,
                    }
                }
                return config.restartResult
            },
            async pause(root) {
                calls.pause.push(root)
                if (config.pauseGate) await config.pauseGate
                if (config.pauseError) throw config.pauseError
                return {}
            },
            async resume(root) {
                calls.resume.push(root)
                if (config.resumeGate) await config.resumeGate
                if (config.resumeError) throw config.resumeError
                return config.resumeResult
            },
            async call(root, method, params) {
                calls.command.push({ root, method, params })
                if (config.commandErrors[method]) throw config.commandErrors[method]
                const result = Object.prototype.hasOwnProperty.call(config.commandResults, method)
                    ? config.commandResults[method]
                    : {}
                return { result }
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
                if (config.confirmError) throw config.confirmError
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
            panelOpen() {
                return config.panelOpen
            },
        },
        taskDialog: {
            open(data) {
                calls.taskDialogOpen.push(data)
            },
            close() {
                calls.taskDialogClose += 1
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

type BackgroundRefreshController = { backgroundRefresh(): Promise<BoardState> }
type ViewForcedState = BoardState & { viewForced?: boolean }

function viewForced(state: BoardState): boolean | undefined {
    return (state as ViewForcedState).viewForced
}

function backgroundRefresh(controller: unknown): Promise<BoardState> {
    return (controller as BackgroundRefreshController).backgroundRefresh()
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

// Boundary kind (R-0003): collaboration test through the owned bridge ports;
// the shell and the host are replaced by recorded in-process doubles.
test("refresh surfaces an engine timeout in the error state instead of an opaque host failure", async () => {
    // Arrange
    const message =
        'Fleet request "ensure" did not finish within 30 seconds, so the panel stopped waiting for it. ' +
        "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart."
    const harness = createBoardHarness({ ensureError: new Error(message) })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, message)
    assert.equal(state.fleetMissing, false)
    assert.equal(state.loaded, false)
})

test("refresh recognizes a missing-board RPC error as the uninitialized state", async () => {
    // Arrange
    const harness = createBoardHarness({
        queryErrors: { board_tasks: new Error("no fleet board under /repo (run `fleetctl init`)") },
    })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.equal(state.error, "")
    assert.equal(state.loaded, false)
    assert.equal(state.refreshing, false)
})

test("refresh recognizes a missing-board error containing internal details on raw text first", async () => {
    // Arrange
    const harness = createBoardHarness({
        queryErrors: {
            board_tasks: new Error(
                "no fleet board under /Users/dev/project/.fleet/board.sqlite3 run fleetctl init ses_abc123",
            ),
        },
    })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.equal(state.error, "")
    assert.equal(state.loaded, false)
})

test("refresh hides internal details from a displayed load error", async () => {
    // Arrange
    const harness = createBoardHarness({
        queryErrors: {
            board_tasks: new Error("SQLite busy at /Users/dev/project/.fleet/board.sqlite3 ses_abc123"),
        },
    })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, false)
    assert.equal(state.error, "Check the Fleet log for details.")
    assert.equal(state.loaded, false)
})

test("refresh keeps unrelated errors that mention initialization out of the empty state", async () => {
    // Arrange
    const harness = createBoardHarness({
        queryErrors: { board_tasks: new Error("backup store not initialized; retry") },
    })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, false)
    assert.equal(state.error, "backup store not initialized; retry")
    assert.equal(state.loaded, false)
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

test("backgroundRefresh skips when no workspace is focused", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.directory, "")
    assert.deepEqual(harness.calls.ensure, [])
    assert.equal(harness.calls.query.length, 0)
})

test("backgroundRefresh skips while a refresh is already in flight", async () => {
    // Arrange
    const harness = createBoardHarness()
    const firstEnsure = deferred<{ initialized: boolean }>()
    let ensureCalls = 0
    harness.bridge.command.ensure = () => {
        ensureCalls += 1
        return firstEnsure.promise
    }
    const pending = harness.controller.refresh("/repo")
    await flush()

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.directory, "/repo")
    assert.equal(ensureCalls, 1)
    assert.equal(harness.calls.query.length, 0)
    firstEnsure.resolve({ initialized: true })
    await pending
})

test("backgroundRefresh skips while a shell action is busy", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ tickGate: gate.promise })
    harness.calls.ensure.length = 0
    const ticking = harness.controller.runTick()
    await flush()

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.busy, true)
    assert.deepEqual(harness.calls.ensure, [])
    gate.resolve()
    await ticking
})

test("backgroundRefresh skips an uninitialized missing board", async () => {
    // Arrange
    const harness = await readyHarness({ initialized: false })
    harness.calls.ensure.length = 0

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.deepEqual(harness.calls.ensure, [])
})

test("backgroundRefresh reloads a focused ready workspace through query ports without ensure", async () => {
    // Arrange
    const harness = await readyHarness()
    harness.calls.ensure.length = 0
    harness.calls.query.length = 0
    harness.calls.loop.length = 0

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.loaded, true)
    assert.deepEqual(harness.calls.ensure, [])
    assert.deepEqual(harness.calls.loop, ["/repo"])
    assert.deepEqual(
        harness.calls.query.map((call) => call.method),
        ["board_tasks", "status"],
    )
})

test("backgroundRefresh skips a shell error state", async () => {
    // Arrange
    const harness = createBoardHarness({ ensureError: new Error("workspace unavailable") })
    await harness.controller.refresh("/repo")

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "workspace unavailable")
    assert.deepEqual(harness.calls.ensure, ["/repo"])
    assert.equal(harness.calls.query.length, 0)
})

test("backgroundRefresh ignores a stale board response after a newer refresh", async () => {
    // Arrange
    const harness = await readyHarness()
    harness.calls.ensure.length = 0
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
    const stale = backgroundRefresh(harness.controller)
    await flush()
    const fresh = harness.controller.refresh("/repo")
    await flush()

    // Act
    secondTasks.resolve({ result: [defaultTask({ id: "T-0002", title: "New" })] })
    await fresh
    firstTasks.resolve({ result: [defaultTask({ id: "T-0001", title: "Old" })] })
    const state = await stale

    // Assert
    assert.equal(state.tasks[0]?.id, "T-0002")
    assert.equal(state.tasks[0]?.title, "New")
    assert.deepEqual(harness.calls.ensure, ["/repo"])
})

test("backgroundRefresh ignores a stale board response while a newer refresh is pending", async () => {
    // Arrange
    const harness = await readyHarness()
    harness.calls.ensure.length = 0
    const staleTasks = deferred<{ result: unknown }>()
    const pendingEnsure = deferred<{ initialized: boolean }>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    let taskCalls = 0
    harness.bridge.query.call = (root, method, params) => {
        if (method === "board_tasks") {
            taskCalls += 1
            if (taskCalls === 1) return staleTasks.promise
            return originalCall(root, method, params)
        }
        return originalCall(root, method, params)
    }
    let manualEnsures = 0
    harness.bridge.command.ensure = () => {
        manualEnsures += 1
        return pendingEnsure.promise
    }
    const stale = backgroundRefresh(harness.controller)
    await flush()
    const fresh = harness.controller.refresh("/repo")
    await flush()

    // Act
    staleTasks.resolve({ result: [defaultTask({ id: "T-0009", title: "Stale" })] })
    const state = await stale

    // Assert
    assert.equal(state.tasks[0]?.id, "T-0001")
    assert.equal(state.tasks[0]?.title, "First task")
    assert.equal(manualEnsures, 1)
    pendingEnsure.resolve({ initialized: true })
    await fresh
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
    assert.equal(viewForced(state), false)
})

test("focus records the forced popup mode in a narrow layout", async () => {
    // Arrange
    const harness = createBoardHarness({ availability: { narrow: true, hasShellTab: true } })

    // Act
    const state = await harness.controller.focus({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.equal(viewForced(state), true)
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
        text: "tick started",
        variant: "success",
    })
    assert.equal(state.loaded, true)
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("runTick without a menu session parents the tick to the focused session", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { sessionId: "ses_focus" } })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true, parent: "ses_focus" } }])
})

test("runTick prefers an explicit menu session over the focused board session", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { sessionId: "ses_focus" } })

    // Act
    await harness.controller.runTick({ id: "ses_menu", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true, parent: "ses_menu" } }])
})

test("runTick omits a blank menu session parent and sends only the forced tick", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    await harness.controller.runTick({ id: "   ", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true } }])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "tick started", variant: "success" })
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

test("runTick surfaces a not-started reason as a warning notice", async () => {
    // Arrange
    const harness = await readyHarness({ tickResult: { started: false, reason: "busy" } })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "busy", variant: "warning" })
})

test("runTick uses the generic warning notice when a tick does not start without a reason", async () => {
    // Arrange
    const harness = await readyHarness({ tickResult: { started: false } })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "tick was not started", variant: "warning" })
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

test("pauseFleet sends only the root command even with a focused session and reloads board state", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { sessionId: "ses_focus" } })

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

test("resumeFleet sends only the root command even with a focused session and resumes ticks", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { sessionId: "ses_focus" } })

    // Act
    await harness.controller.resumeFleet()

    // Assert
    assert.deepEqual(harness.calls.resume, ["/repo"])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Auto ticks resumed.", variant: "success" })
})

test("resumeFleet notices with a warning instead of claiming a resume while a scheduled pause still holds", async () => {
    // Arrange
    const harness = await readyHarness({
        resumeResult: { paused: true, paused_reason: "peak hours 01:00-04:00 UTC" },
    })

    // Act
    await harness.controller.resumeFleet()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Manual pause cleared. Auto ticks remain paused: peak hours 01:00-04:00 UTC",
        variant: "warning",
    })
})

test("resumeFleet hides internal pause reasons from the public notice", async () => {
    // Arrange
    const harness = await readyHarness({
        resumeResult: { paused: true, paused_reason: "session ses_abc123 at /Users/dev/project" },
    })

    // Act
    await harness.controller.resumeFleet()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Manual pause cleared. Auto ticks remain paused.",
        variant: "warning",
    })
})

test("runTick hides internal tick errors from the public notice", async () => {
    // Arrange
    const harness = await readyHarness({
        tickError: new Error("engine busy at /Users/dev/project/.fleet/board.sqlite3 ses_abc123"),
    })

    // Act
    await harness.controller.runTick()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Check the Fleet log for details.",
        variant: "error",
    })
})

test("pauseFleet hides internal pause errors from the public notice", async () => {
    // Arrange
    const harness = await readyHarness({
        pauseError: new Error("rpc failed for ses_abc123 at /Users/dev/project"),
    })

    // Act
    await harness.controller.pauseFleet()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Check the Fleet log for details.",
        variant: "error",
    })
})

test("pause hides an internal paused reason while keeping the paused state", async () => {
    // Arrange
    const harness = await readyHarness({
        status: {
            paused: true,
            paused_reason: "session ses_abc123 at /Users/dev/project/.fleet/board.sqlite3",
            counts: { ready: 1 },
        },
    })

    // Act
    const state = await harness.controller.refresh("/repo")
    const projected = model.boardModel(state, 0)

    // Assert
    assert.equal(projected.paused, true)
    assert.equal(projected.counts.includes("PAUSED"), true)
    assert.equal(projected.counts.includes("ses_"), false)
    assert.equal(projected.counts.includes("/Users/"), false)
})

test("restartLoop requires a ready workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.restartLoop.length, 0)
    assert.equal(state.restarting, false)
})

const restartReplyCases: Array<{
    name: string
    reply: RestartReply
    text: string
    variant: string
    loopSession: string
}> = [
    {
        name: "restarted",
        reply: { ok: true, action: "restarted", session: "ses_new", previous_session: "ses_loop" },
        text: "Fleet loop restarted.",
        variant: "success",
        loopSession: "ses_new",
    },
    {
        name: "restarted with retirement failure and next step",
        reply: {
            ok: true,
            action: "restarted",
            session: "ses_new",
            previous_session: "ses_loop",
            retirement_failed: true,
            next_step: "Retire it manually.",
        },
        text: "Fleet loop restarted. The previous Fleet loop could not be retired.",
        variant: "default",
        loopSession: "ses_new",
    },
    {
        name: "already_replaced",
        reply: { ok: true, action: "already_replaced", session: "ses_live" },
        text: "Fleet loop already replaced. Nothing was changed.",
        variant: "default",
        loopSession: "ses_loop",
    },
    {
        name: "busy",
        reply: { ok: false, action: "busy", next_step: "Wait for the tick." },
        text: "Another Fleet loop operation is running. Try again.",
        variant: "default",
        loopSession: "ses_loop",
    },
    {
        name: "no_session",
        reply: { ok: false, action: "no_session", next_step: "Run a tick first." },
        text: "No Fleet loop is running. Run a tick first.",
        variant: "default",
        loopSession: "ses_loop",
    },
    {
        name: "failed",
        reply: { ok: false, action: "failed", error: "engine refused" },
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
        loopSession: "ses_loop",
    },
    {
        name: "config-error",
        reply: { ok: false, action: "config-error", error: "invalid loop model" },
        text: "Fleet loop restart failed. Check the Fleet loop model configuration.",
        variant: "error",
        loopSession: "ses_loop",
    },
    {
        name: "unknown action",
        reply: { ok: false, action: "mystery" },
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
        loopSession: "ses_loop",
    },
]

for (const entry of restartReplyCases) {
    test(`restartLoop reports the ${entry.name} reply and refreshes the board`, async () => {
        // Arrange
        const harness = await readyHarness({
            loop: { session: "ses_loop", running: true, parent: "ses_parent", ticks: 3 },
            restartResult: entry.reply,
        })

        // Act
        const state = await harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })

        // Assert
        assert.deepEqual(harness.calls.restartLoop, [
            { root: "/repo", options: { expectedSession: "ses_loop", parent: "ses_main" } },
        ])
        assert.deepEqual(harness.calls.notify.at(-1), { text: entry.text, variant: entry.variant })
        assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
        assert.equal(state.loop?.session, entry.loopSession)
    })
}

test("restartLoop without a loop session omits expected_session and passes no parent when no session is known", async () => {
    // Arrange
    const harness = await readyHarness({
        loop: null,
        restartResult: { ok: false, action: "no_session", next_step: "Run a tick first." },
    })

    // Act
    const state = await harness.controller.restartLoop()

    // Assert
    assert.deepEqual(harness.calls.restartLoop, [{ root: "/repo", options: {} }])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "No Fleet loop is running. Run a tick first.",
        variant: "default",
    })
    assert.equal(state.loop, null)
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("restartLoop uses the focused board session id as parent when no session is supplied", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { sessionId: "ses_focus" } })

    // Act
    await harness.controller.restartLoop()

    // Assert
    assert.deepEqual(harness.calls.restartLoop, [
        { root: "/repo", options: { expectedSession: "ses_child", parent: "ses_focus" } },
    ])
})

test("restartLoop reports an RPC failure without refreshing the board", async () => {
    // Arrange
    const harness = await readyHarness({ restartError: new Error("restart denied") })

    // Act
    const state = await harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 1)
    assert.equal(state.restarting, false)
})

test("restartLoop rejects a stale reply after the workspace switches while the RPC is pending", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ restartGate: gate.promise })
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    const originalLoop = harness.bridge.query.loop.bind(harness.bridge.query)
    harness.bridge.query.call = (root, method, params) => {
        if (root === "/other" && method === "board_tasks") {
            return Promise.resolve({ result: [defaultTask({ id: "T-9999", title: "Other workspace" })] })
        }
        if (root === "/other" && method === "status") {
            return Promise.resolve({ result: { paused: false, counts: { ready: 1 } } })
        }
        return originalCall(root, method, params)
    }
    harness.bridge.query.loop = (root) =>
        root === "/other"
            ? Promise.resolve({ paused: false, ticks: 0, session: "ses_other", running: true })
            : originalLoop(root)
    const pending = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()
    await harness.controller.focus({ id: "ses_b", directory: "/other" })
    harness.calls.notify.length = 0
    const repoLoads = harness.calls.query.filter(
        (call) => call.root === "/repo" && call.method === "board_tasks",
    ).length

    // Act
    gate.resolve()
    const state = await pending

    // Assert
    assert.equal(state.directory, "/other")
    assert.equal(state.tasks[0]?.id, "T-9999")
    assert.equal(state.loop?.session, "ses_other")
    assert.equal(
        harness.calls.query.filter((call) => call.root === "/repo" && call.method === "board_tasks").length,
        repoLoads,
    )
    assert.deepEqual(harness.calls.notify, [])
    assert.equal(state.restarting, false)
})

test("restartLoop ignores a stale RPC failure after the workspace switches", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ restartGate: gate.promise, restartError: new Error("restart denied") })
    const pending = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()
    await harness.controller.focus({ id: "ses_b", directory: "/other" })
    harness.calls.notify.length = 0

    // Act
    gate.resolve()
    const state = await pending

    // Assert
    assert.equal(state.directory, "/other")
    assert.deepEqual(harness.calls.notify, [])
    assert.equal(state.restarting, false)
})

test("restartLoop reload ignores a stale board response after the workspace switches", async () => {
    // Arrange
    const harness = await readyHarness()
    const reloadTasks = deferred<{ result: unknown }>()
    const otherEnsure = deferred<{ initialized: boolean }>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    let repoTaskCalls = 0
    harness.bridge.query.call = (root, method, params) => {
        if (root === "/repo" && method === "board_tasks") {
            repoTaskCalls += 1
            if (repoTaskCalls > 1) return reloadTasks.promise
        }
        if (root === "/other" && method === "board_tasks") {
            return Promise.resolve({ result: [defaultTask({ id: "T-9999", title: "Other workspace" })] })
        }
        return originalCall(root, method, params)
    }
    harness.bridge.command.ensure = (root) =>
        root === "/other" ? otherEnsure.promise : Promise.resolve({ initialized: true })
    const pending = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()
    const switched = harness.controller.focus({ id: "ses_b", directory: "/other" })
    await flush()
    const repoLoads = repoTaskCalls

    try {
        // Act
        reloadTasks.resolve({ result: [defaultTask({ id: "T-0009", title: "Stale workspace" })] })
        await pending

        // Assert
        assert.equal(harness.controller.state().directory, "/other")
        assert.deepEqual(harness.controller.state().tasks, [])
        assert.equal(repoTaskCalls, repoLoads)
        assert.deepEqual(harness.calls.notify.at(-1), {
            text: "Fleet loop restarted.",
            variant: "success",
        })
    } finally {
        otherEnsure.resolve({ initialized: true })
        await switched
    }
})

test("restartLoop ignores a repeat press while a restart is in flight", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ restartGate: gate.promise })
    harness.calls.notify.length = 0
    const first = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()

    try {
        // Act
        const state = await harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })

        // Assert
        assert.equal(state.restarting, true)
        assert.equal(harness.calls.restartLoop.length, 1)
        assert.equal(harness.calls.notify.length, 0)
    } finally {
        gate.resolve()
        await first
    }
})

test("restartLoop completion clears loading and reports fixed copy", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ restartGate: gate.promise })
    const first = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()
    harness.calls.notify.length = 0

    // Act
    gate.resolve()
    const final = await first

    // Assert
    assert.equal(final.restarting, false)
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Fleet loop restarted.",
        variant: "success",
    })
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
    assert.equal(state.sort.active?.direction, "desc")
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

test("openRules closes an open task detail so only one region is active", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-0001", title: "Rule one" }] })
    await harness.controller.openTask("T-0001")

    // Act
    const state = await harness.controller.openRules()

    // Assert
    assert.equal(state.rules.open, true)
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.detail.history, [])
})

test("openRules ignores a stale task detail response", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-0001", title: "Rule one" }] })
    const show = deferred<{ result: unknown }>()
    const originalCall = harness.bridge.query.call.bind(harness.bridge.query)
    harness.bridge.query.call = (root, method, params) => {
        if (method === "show") return show.promise
        return originalCall(root, method, params)
    }
    const opening = harness.controller.openTask("T-0001")
    await flush()

    // Act
    await harness.controller.openRules()
    show.resolve({ result: defaultTask() })
    const state = await opening

    // Assert
    assert.equal(state.rules.open, true)
    assert.equal(state.detail.id, "")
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

test("refreshRules hides internal details from its inline error", async () => {
    // Arrange
    const harness = await readyHarness({
        queryErrors: { rules: new Error("sqlite locked at /Users/dev/project/.fleet/board.sqlite3") },
    })

    // Act
    const state = await harness.controller.refreshRules()

    // Assert
    assert.equal(state.rules.error, "Check the Fleet log for details.")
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

test("refreshGlossary without a workspace reports an inline error", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.refreshGlossary()

    // Assert
    assert.equal(state.glossary.error, "no workspace folder is available")
    assert.equal(state.glossary.loading, false)
    assert.equal(harness.calls.query.length, 0)
})

test("openGlossary loads glossary terms through the query port only", async () => {
    // Arrange
    const terms: BoardGlossaryTerm[] = [
        { term: "workspace", definition: "Shared root.", aliases: ["working directory"] },
        { term: "agent", definition: "Prompt file." },
    ]
    const harness = await readyHarness({ glossary: terms })
    harness.calls.query.length = 0
    harness.calls.command.length = 0

    // Act
    const state = await harness.controller.openGlossary()

    // Assert
    assert.equal(state.glossary.open, true)
    assert.equal(state.glossary.loading, false)
    assert.deepEqual(state.glossary.terms, terms)
    assert.deepEqual(harness.calls.query, [{ root: "/repo", method: "glossary", params: {} }])
    assert.deepEqual(harness.calls.command, [])
})

test("openGlossary closes an open rules panel", async () => {
    // Arrange
    const harness = await readyHarness({
        rules: [{ id: "R-0001", title: "Rule one" }],
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })
    await harness.controller.openRules()

    // Act
    const state = await harness.controller.openGlossary()

    // Assert
    assert.equal(state.rules.open, false)
    assert.equal(state.glossary.open, true)
})

test("openGlossary closes an open task detail so only one region is active", async () => {
    // Arrange
    const harness = await readyHarness({ glossary: [{ term: "agent", definition: "Prompt file." }] })
    await harness.controller.openTask("T-0001")

    // Act
    const state = await harness.controller.openGlossary()

    // Assert
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.detail.history, [])
    assert.equal(state.glossary.open, true)
})

test("openGlossary from an overlay in popup mode closes detail and restores the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = await harness.controller.openGlossary()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(state.glossary.open, true)
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_child", directory: "/repo" }])
})

test("openGlossary with the side panel open does not reopen the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        panelOpen: true,
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.openGlossary()

    // Assert
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("openGlossary without detail in popup mode keeps the board popup in place", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })

    // Act
    const state = await harness.controller.openGlossary()

    // Assert
    assert.equal(state.glossary.open, true)
    assert.equal(harness.calls.taskDialogClose, 0)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("refreshGlossary normalizes a non-array terms payload", async () => {
    // Arrange
    const harness = await readyHarness({ glossaryResult: { terms: "broken" } })

    // Act
    const state = await harness.controller.refreshGlossary()

    // Assert
    assert.deepEqual(state.glossary.terms, [])
    assert.equal(state.glossary.error, "")
})

test("refreshGlossary handles a null glossary result", async () => {
    // Arrange
    const harness = await readyHarness({ glossaryResult: null })

    // Act
    const state = await harness.controller.refreshGlossary()

    // Assert
    assert.deepEqual(state.glossary.terms, [])
})

test("refreshGlossary reports query failures inline", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { glossary: new Error("glossary unavailable") } })

    // Act
    const state = await harness.controller.refreshGlossary()

    // Assert
    assert.equal(state.glossary.error, "glossary unavailable")
    assert.equal(state.glossary.loading, false)
})

test("closeGlossary hides the glossary projection without an RPC", async () => {
    // Arrange
    const harness = await readyHarness({ glossary: [{ term: "agent", definition: "Prompt file." }] })
    await harness.controller.openGlossary()
    const queryCount = harness.calls.query.length

    // Act
    const state = harness.controller.closeGlossary()

    // Assert
    assert.equal(state.glossary.open, false)
    assert.equal(harness.calls.query.length, queryCount)
})

test("refresh keeps an open glossary in step with the board", async () => {
    // Arrange
    const harness = await readyHarness({ glossary: [] })
    await harness.controller.openGlossary()
    harness.config.glossary = [{ term: "board", definition: "Local task store." }]
    harness.calls.query.length = 0

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.glossary.open, true)
    assert.equal(state.glossary.terms[0]?.term, "board")
    assert.deepEqual(
        harness.calls.query.map((call) => call.method),
        ["board_tasks", "status", "glossary"],
    )
})

test("backgroundRefresh reloads an open glossary through query ports without commands", async () => {
    // Arrange
    const harness = await readyHarness({ glossary: [{ term: "agent", definition: "Prompt file." }] })
    await harness.controller.openGlossary()
    harness.calls.ensure.length = 0
    harness.calls.command.length = 0
    harness.calls.query.length = 0

    // Act
    const state = await backgroundRefresh(harness.controller)

    // Assert
    assert.equal(state.glossary.open, true)
    assert.equal(state.glossary.terms[0]?.term, "agent")
    assert.deepEqual(harness.calls.ensure, [])
    assert.deepEqual(harness.calls.command, [])
    assert.deepEqual(
        harness.calls.query.map((call) => call.method),
        ["board_tasks", "status", "glossary"],
    )
})

test("openRules closes an open glossary", async () => {
    // Arrange
    const harness = await readyHarness({
        rules: [{ id: "R-0001", title: "Rule one" }],
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })
    await harness.controller.openGlossary()

    // Act
    const state = await harness.controller.openRules()

    // Assert
    assert.equal(state.glossary.open, false)
    assert.equal(state.rules.open, true)
})

test("openTask closes an open glossary", async () => {
    // Arrange
    const harness = await readyHarness({ glossary: [{ term: "agent", definition: "Prompt file." }] })
    await harness.controller.openGlossary()

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.equal(state.glossary.open, false)
    assert.equal(state.detail.id, "T-0001")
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

test("openTask closes the rules panel so only one region is active", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-0001", title: "Rule one" }] })
    await harness.controller.openRules()

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(state.rules.open, false)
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
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    harness.calls.query.length = 0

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
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")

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
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    await harness.controller.openLinkedTask("T-0002")

    // Act
    const state = await harness.controller.backDetail()

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.deepEqual(state.detail.history, [])
})

test("jumpDetail ignores the link to the task already open", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    harness.calls.query.length = 0

    // Act
    const state = await harness.controller.jumpDetail("T-0001", 0)

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 0)
})

test("jumpDetail trims the history to the selected trail entry", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    await harness.controller.openLinkedTask("T-0002")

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
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    await harness.controller.openLinkedTask("T-0002")
    harness.calls.query.length = 0

    // Act
    const state = await harness.controller.refreshDetail()

    // Assert
    assert.equal(state.detail.id, "T-0002")
    assert.deepEqual(state.detail.history, ["T-0001"])
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 1)
})

test("closeDetail clears the open task and history", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.closeDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(state.detail.task, null)
    assert.deepEqual(state.detail.history, [])
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("openTask opens the host task detail dialog with the workspace", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    await harness.controller.openTask("T-0001")

    // Assert
    assert.deepEqual(harness.calls.taskDialogOpen, [{ sessionId: "", directory: "/repo" }])
    assert.equal(harness.calls.taskDialogClose, 0)
})

test("navigating to a linked task keeps the already open task dialog", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.openLinkedTask("T-0002")

    // Assert
    assert.equal(harness.calls.taskDialogOpen.length, 1)
    assert.equal(harness.controller.state().detail.id, "T-0002")
})

test("opening a task without a workspace still opens the task dialog error overlay", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.openTask("T-0001")

    // Assert
    assert.equal(state.detail.error, "no workspace folder is available")
    assert.deepEqual(harness.calls.taskDialogOpen, [{ sessionId: "", directory: "" }])
})

test("navigating without a workspace keeps the already open error overlay", async () => {
    // Arrange
    const harness = createBoardHarness()
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.openLinkedTask("T-0002")

    // Assert
    assert.equal(harness.calls.taskDialogOpen.length, 1)
})

test("closeDetail in popup mode closes the task dialog and reopens the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.closeDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_child", directory: "/repo" }])
})

test("closeDetail without an open task does not touch host dialogs", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
    })

    // Act
    const state = harness.controller.closeDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.taskDialogClose, 0)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("dismissDetail clears side-panel detail without closing the host dialog again", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.dismissDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.taskDialogClose, 0)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("dismissDetail in popup mode clears detail and reopens the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.dismissDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.taskDialogClose, 0)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_child", directory: "/repo" }])
})

test("dismissDetail with the side panel open never reopens the board popup even in a stale popup mode", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        panelOpen: true,
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.dismissDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.deepEqual(harness.calls.openPopup, [])
})

test("closeDetail with the side panel open closes the task dialog without reopening the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        panelOpen: true,
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = harness.controller.closeDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("openRules with the side panel open does not reopen the board popup over the panel", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        panelOpen: true,
        rules: [{ id: "R-0001", title: "Rule one" }],
    })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.openRules()

    // Assert
    assert.deepEqual(harness.calls.openPopup, [])
})

test("dismissing the task dialog twice restores the board popup only once", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
    })
    await harness.controller.openTask("T-0001")
    harness.controller.dismissDetail()

    // Act
    harness.controller.dismissDetail()

    // Assert
    assert.equal(harness.calls.openPopup.length, 1)
})

test("a refresh after dismissing the task dialog does not reopen any dialog", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "side" },
        panelOpen: true,
    })
    await harness.controller.openTask("T-0001")
    harness.controller.dismissDetail()

    // Act
    await harness.controller.refreshDetail()
    await harness.controller.refresh("/repo")

    // Assert
    assert.equal(harness.calls.taskDialogOpen.length, 1)
    assert.deepEqual(harness.calls.openPopup, [])
})

test("dismissDetail without an open task leaves popup dialogs alone", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
    })

    // Act
    const state = harness.controller.dismissDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.deepEqual(harness.calls.openPopup, [])
})

test("openRules from an overlay in popup mode closes detail and restores the board popup", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        rules: [{ id: "R-0001", title: "Rule one" }],
    })
    await harness.controller.openTask("T-0001")

    // Act
    const state = await harness.controller.openRules()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(state.rules.open, true)
    assert.equal(harness.calls.taskDialogClose, 1)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_child", directory: "/repo" }])
})

test("openRules without detail in popup mode keeps the board popup in place", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_child", viewMode: "popup" },
        rules: [{ id: "R-0001", title: "Rule one" }],
    })

    // Act
    const state = await harness.controller.openRules()

    // Assert
    assert.equal(state.rules.open, true)
    assert.equal(harness.calls.taskDialogClose, 0)
    assert.deepEqual(harness.calls.openPopup, [])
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
    const harness = await readyHarness({ selects: ["show"] })

    // Act
    const state = await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(state.detail.task?.id, "T-0001")
    assert.equal(harness.calls.command.length, 0)
})

test("taskActions selects a task when none is open and runs a simple command", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["T-0001", "claim"], prompts: ["worker"] })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "claim",
        params: { id: "T-0001", owner: "worker" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 claimed", variant: "success" })
})

test("taskActions loads archived tasks through the list query for selection", async () => {
    // Arrange
    const archived = defaultTask({
        id: "T-0009",
        title: "Archived task",
        archived_at: "2026-01-03T00:00:00Z",
    })
    const harness = await readyHarness({
        tasks: [defaultTask()],
        queryResults: { list: [archived] },
        showResult: (id) => (id === "T-0009" ? archived : null),
        selects: ["T-0009", "restore"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(
        harness.calls.query.find((call) => call.method === "list"),
        {
            root: "/repo",
            method: "list",
            params: { include_archived: true },
        },
    )
    assert.deepEqual(harness.calls.selects[0]?.options, [{ value: "T-0009", label: "T-0009 · Archived task" }])
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "restore",
        params: { id: "T-0009" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0009 restored", variant: "success" })
})

test("taskActions falls back to loaded board tasks when the list query fails", async () => {
    // Arrange
    const harness = await readyHarness({
        queryErrors: { list: new Error("list unavailable") },
        selects: ["T-0001", "claim"],
        prompts: ["worker"],
    })

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "claim",
        params: { id: "T-0001", owner: "worker" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 claimed", variant: "success" })
})

test("taskActions uses the open detail task and refreshes that detail after a command", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["claim"],
        prompts: ["worker"],
    })
    await harness.controller.openTask("T-0001")
    harness.calls.query.length = 0

    // Act
    await harness.controller.taskActions()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", owner: "worker" })
    assert.equal(harness.calls.query.filter((call) => call.method === "show").length, 2)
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
    const harness = await readyHarness({
        selects: ["block"],
        prompts: ["  waiting on build  "],
        confirms: [true],
    })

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
    const harness = await readyHarness({
        selects: ["cancel"],
        prompts: ["obsolete"],
        confirms: [true],
    })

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
        tasks: [defaultTask({ status: "blocked", blocked_reason: "waiting" })],
        selects: ["unblock"],
        confirms: [true],
        commandErrors: { unblock: new Error("unblock failed") },
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Unblock failed: unblock failed",
        variant: "error",
    })
})

test("context requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("context shows the workspace context in an alert", async () => {
    // Arrange
    const harness = await readyHarness({ contextText: "branch main · clean" })

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.query.at(-1), { root: "/repo", method: "context", params: {} })
    assert.deepEqual(harness.calls.alerts, [{ title: "Workspace context", body: "branch main · clean" }])
})

test("context falls back to a placeholder when no context text is returned", async () => {
    // Arrange
    const harness = await readyHarness({ contextText: null })

    // Act
    await harness.controller.context()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Workspace context", body: "No context." }])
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

test("fleetActions appends Open glossary after the existing actions", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.deepEqual(harness.calls.selects[0], {
        title: "Fleet actions",
        options: [
            { value: "context", label: "Workspace context" },
            { value: "loop", label: "Open Fleet loop" },
            { value: "orchestrator", label: "Orchestrator" },
            { value: "task", label: "Task actions" },
            { value: "open_rules", label: "Open rules panel" },
            { value: "rules", label: "Project rules" },
            { value: "maintenance", label: "Maintenance" },
            { value: "sync", label: "Board sync" },
            { value: "open_glossary", label: "Open glossary" },
        ],
    })
})

test("fleetActions opens the glossary panel through the query port only", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["open_glossary"],
        glossary: [{ term: "agent", definition: "Prompt file." }],
    })
    harness.calls.query.length = 0
    harness.calls.command.length = 0

    // Act
    const state = await harness.controller.fleetActions()

    // Assert
    assert.equal(state.glossary.open, true)
    assert.equal(state.glossary.terms[0]?.term, "agent")
    assert.deepEqual(harness.calls.query, [{ root: "/repo", method: "glossary", params: {} }])
    assert.deepEqual(harness.calls.command, [])
})

test("fleetActions opens workspace context", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["context"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.title, "Workspace context")
})

test("fleetActions opens the loop session", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["loop"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_child"])
})

test("fleetActions opens the project rules menu", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["rules", "list"],
        rulesResult: { count: 1, markdown: "- R-0001 must test" },
    })

    // Act
    const state = await harness.controller.fleetActions()

    // Assert
    assert.equal(state.rules.open, false)
    assert.deepEqual(harness.calls.alerts.at(-1), {
        title: "Project rules",
        body: "- R-0001 must test",
    })
})

test("fleetActions opens the rules panel", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["open_rules"],
        rules: [{ id: "R-0001", title: "Rule one" }],
    })

    // Act
    const state = await harness.controller.fleetActions()

    // Assert
    assert.equal(state.rules.open, true)
    assert.equal(state.rules.rules[0]?.id, "R-0001")
})

test("fleetActions opens the orchestrator session", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["orchestrator"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.deepEqual(
        harness.calls.selects[0]?.options.find((option) => option.value === "orchestrator"),
        {
            value: "orchestrator",
            label: "Orchestrator",
        },
    )
    assert.deepEqual(harness.calls.tabs, ["ses_parent"])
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

test("openOrchestrator reports when no orchestrator session exists", async () => {
    // Arrange
    const harness = await readyHarness({ loop: { session: "ses_child" } })

    // Act
    harness.controller.openOrchestrator()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No orchestrator session.", variant: "default" })
})

test("openOrchestrator treats the orchestrator's own session as no parent link", async () => {
    // Arrange
    const harness = await readyHarness({
        loop: { session: "ses_child", parent: "ses_child" },
        initialStateOverrides: { sessionId: "ses_child" },
    })

    // Act
    harness.controller.openOrchestrator()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "No orchestrator session.", variant: "default" })
})

test("openOrchestrator falls back to the shell loop after a failed board load", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { board_tasks: new Error("connection refused") } })

    // Act
    harness.controller.openOrchestrator()

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_parent"])
})

test("openOrchestrator opens the parent session tab", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    harness.controller.openOrchestrator()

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
    assert.equal(viewForced(state), false)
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
    assert.equal(viewForced(state), true)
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
    const state = await harness.controller.switchView(null)

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "Open a session first.", variant: "default" }])
    assert.equal(state.viewMode, "side")
})

test("switchView with a session lacking a directory asks the user to open one first", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.switchView({ id: "ses_1", directory: "" })

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "Open a session first.", variant: "default" }])
})

test("switchView forces the popup in a narrow layout without a dead-end toast", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: true, hasShellTab: true } })
    harness.calls.ensure.length = 0
    harness.calls.query.length = 0

    // Act
    const state = await harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.equal(viewForced(state), true)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify, [])
    assert.deepEqual(harness.calls.ensure, ["/repo"])
    assert.deepEqual(
        harness.calls.query.map((call) => call.method),
        ["board_tasks", "status"],
    )
})

test("switchView forces the popup when the session has no shell tab", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: false, hasShellTab: false } })

    // Act
    const state = await harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(viewForced(state), true)
    assert.equal(harness.calls.openPopup.length, 1)
    assert.equal(harness.calls.openSide.length, 0)
})

test("switchView toggles from the side panel to the popup", async () => {
    // Arrange
    const harness = await readyHarness({ availability: { narrow: false, hasShellTab: true } })
    harness.calls.ensure.length = 0

    // Act
    const state = await harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "popup")
    assert.equal(viewForced(state), false)
    assert.deepEqual(harness.calls.openPopup, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Fleet board opens as a popup.", variant: "default" })
    assert.deepEqual(harness.calls.ensure, ["/repo"])
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("switchView toggles from the popup back to the side panel", async () => {
    // Arrange
    const harness = await readyHarness({
        availability: { narrow: false, hasShellTab: true },
        initialStateOverrides: { viewMode: "popup" },
    })

    // Act
    const state = await harness.controller.switchView({ id: "ses_1", directory: "/repo" })

    // Assert
    assert.equal(state.viewMode, "side")
    assert.equal(harness.calls.closePopup, 1)
    assert.deepEqual(harness.calls.openSide, [{ sessionId: "ses_1", directory: "/repo" }])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Fleet board opens in the side panel.",
        variant: "default",
    })
    assert.equal(harness.calls.query.filter((call) => call.method === "board_tasks").length, 2)
})

test("refresh clears stale read-model state after a general load failure", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-1", title: "Rule", text: "Text" }] })
    await harness.controller.openTask("T-0001")
    await harness.controller.openRules()
    harness.config.queryErrors.board_tasks = new Error("server offline")

    // Act
    const state = await harness.controller.refresh("/other")

    // Assert
    assert.equal(state.error, "server offline")
    assert.deepEqual(state.tasks, [])
    assert.equal(state.status, null)
    assert.equal(state.loaded, false)
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.rules.rules, [])
})

test("refresh clears stale read-model state when the board is missing", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-1", title: "Rule", text: "Text" }] })
    await harness.controller.openTask("T-0001")
    await harness.controller.openRules()
    harness.config.queryErrors.board_tasks = new Error("fleet is not initialized at /repo")

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.fleetMissing, true)
    assert.equal(state.loaded, false)
    assert.deepEqual(state.tasks, [])
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.rules.rules, [])
})

test("refresh clears stale read-model state when the shell enters an error phase", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-1", title: "Rule", text: "Text" }] })
    await harness.controller.openTask("T-0001")
    await harness.controller.openRules()
    harness.config.ensureError = new Error("workspace unavailable")

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.deepEqual(state.tasks, [])
    assert.equal(state.status, null)
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.rules.rules, [])
})

test("refresh treats a non-string directory as an empty workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.refresh(null)

    // Assert
    assert.equal(state.error, "no workspace folder is available")
    assert.equal(harness.calls.ensure.length, 0)
})

test("focus clears stale read-model state when the session changes", async () => {
    // Arrange
    const harness = await readyHarness({ rules: [{ id: "R-1", title: "Rule", text: "Text" }] })
    await harness.controller.openTask("T-0001")
    await harness.controller.openRules()
    harness.config.queryErrors.board_tasks = new Error("load failed")
    const before = harness.config.tasks

    // Act
    const state = await harness.controller.focus({ id: "ses_other", directory: "/other" })

    // Assert
    assert.deepEqual(before.length, 1)
    assert.deepEqual(state.tasks, [])
    assert.equal(state.status, null)
    assert.equal(state.detail.id, "")
    assert.deepEqual(state.rules.rules, [])
    assert.equal(state.error, "load failed")
})

test("focus on the unchanged session keeps the current read model until reload", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: { sessionId: "ses_same" },
        rules: [{ id: "R-1", title: "Rule", text: "Text" }],
    })
    await harness.controller.openTask("T-0001")
    await harness.controller.openRules()
    harness.config.queryErrors.board_tasks = new Error("load failed")

    // Act
    const state = await harness.controller.focus({ id: "ses_same", directory: "/repo" })

    // Assert
    assert.equal(state.error, "load failed")
    assert.deepEqual(state.tasks, [])
    assert.equal(state.sessionId, "ses_same")
})

test("runTick returns quietly while another shell action is busy", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ tickGate: gate.promise })
    harness.calls.notify.length = 0
    harness.calls.query.length = 0
    const first = harness.controller.runTick()
    await flush()

    // Act
    const state = await harness.controller.runTick()

    // Assert
    assert.equal(state.busy, true)
    assert.equal(harness.calls.notify.length, 0)
    assert.equal(harness.calls.query.length, 0)
    gate.resolve()
    await first
})

test("pauseFleet returns quietly while another shell action is busy", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ pauseGate: gate.promise })
    harness.calls.notify.length = 0
    harness.calls.query.length = 0
    const first = harness.controller.pauseFleet()
    await flush()

    // Act
    const state = await harness.controller.pauseFleet()

    // Assert
    assert.equal(state.busy, true)
    assert.equal(harness.calls.notify.length, 0)
    assert.equal(harness.calls.query.length, 0)
    gate.resolve()
    await first
})

test("addAttachment requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    const state = await harness.controller.addAttachment()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.command.length, 0)
    assert.equal(state.loaded, false)
})

test("addAttachment asks for an open task first", async () => {
    // Arrange
    const harness = await readyHarness()

    // Act
    await harness.controller.addAttachment()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "Open a task first.", variant: "default" }])
    assert.equal(harness.calls.command.length, 0)
})

test("addAttachment returns when the file prompt is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: [null] })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.addAttachment()

    // Assert
    assert.equal(harness.calls.command.length, 0)
})

test("addAttachment prompts for metadata and dispatches attach_file", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["notes.txt", "text/plain", "YWJj"],
        showResult: () => defaultTask({ attachments: [] }),
    })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.addAttachment()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "attach_file",
        params: { id: "T-0001", file_name: "notes.txt", media_type: "text/plain", content: "YWJj" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 attachment added", variant: "success" })
})

test("addAttachment reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["notes.txt", "text/plain", "YWJj"],
        commandErrors: { attach_file: new Error("too large") },
    })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.addAttachment()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Attachment add failed: too large",
        variant: "error",
    })
})

test("openAttachment requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.openAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.query.length, 0)
})

test("openAttachment shows attachment metadata and decoded length", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { open_attachment: { content_base64: "YWJj" } },
    })
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.openAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.query.at(-1), {
        root: "/repo",
        method: "open_attachment",
        params: { id: "", attachment_id: "att1" },
    })
    assert.equal(harness.calls.alerts.at(-1)?.title, "Attachment notes.txt")
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("bytes 4"), true)
})

test("openAttachment falls back to an empty response and reports failures", async () => {
    // Arrange
    const harness = await readyHarness({ queryResults: { open_attachment: null } })
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.openAttachment(attachment)

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("bytes 0"), true)
})

test("openAttachment reports query failures as a toast", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { open_attachment: new Error("missing bytes") } })
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.openAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Attachment open failed: missing bytes",
        variant: "error",
    })
})

test("removeAttachment requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.removeAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("removeAttachment returns when confirmation is declined", async () => {
    // Arrange
    const harness = await readyHarness({ confirms: [false] })
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.removeAttachment(attachment)

    // Assert
    assert.equal(harness.calls.command.length, 0)
})

test("removeAttachment confirms and dispatches remove_attachment", async () => {
    // Arrange
    const harness = await readyHarness({ confirms: [true] })
    await harness.controller.openTask("T-0001")
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.removeAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "remove_attachment",
        params: { id: "T-0001", attachment_id: "att1" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 attachment removed", variant: "success" })
})

test("removeAttachment reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        confirms: [true],
        commandErrors: { remove_attachment: new Error("locked") },
    })
    await harness.controller.openTask("T-0001")
    const attachment = {
        id: "att1",
        displayName: "notes.txt",
        mediaType: "text/plain",
        sizeLabel: "2 B",
        storagePath: "notes.txt",
        sha256: "abc",
        byteSize: 2,
    }

    // Act
    await harness.controller.removeAttachment(attachment)

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Attachment remove failed: locked",
        variant: "error",
    })
})

test("taskActions attaches a session for a doing task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "doing" })],
        selects: ["attach"],
        prompts: ["ses_child"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "attach",
        params: { id: "T-0001", session: "ses_child" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 attached", variant: "success" })
})

test("taskActions records a checkpoint for a doing task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "doing" })],
        selects: ["checkpoint"],
        prompts: ["note", "next"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "checkpoint",
        params: { id: "T-0001", note: "note", next: "next" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 checkpointed", variant: "success" })
})

test("taskActions hands off a doing task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "doing" })],
        selects: ["handoff"],
        prompts: ["note", "next"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "handoff",
        params: { id: "T-0001", note: "note", next: "next" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 handed off", variant: "success" })
})

test("taskActions submits a doing task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "doing" })],
        selects: ["submit"],
        prompts: ["summary", "evidence"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "submit",
        params: { id: "T-0001", summary: "summary", evidence: "evidence" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 submitted", variant: "success" })
})

test("taskActions records a review for a review task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "review" })],
        selects: ["review", "primary", "BLOCK"],
        prompts: ["summary", "findings"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "review",
        params: { id: "T-0001", family: "primary", verdict: "BLOCK", summary: "summary", findings: "findings" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 review recorded", variant: "success" })
})

test("taskActions records a verification for a review task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "review" })],
        selects: ["verify", "FAIL"],
        prompts: ["evidence"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "verify",
        params: { id: "T-0001", status: "FAIL", evidence: "evidence" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 verification recorded", variant: "success" })
})

test("taskActions finishes a review task with a degraded reason", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "review" })],
        selects: ["finish"],
        confirms: [true],
        prompts: ["summary", "degraded"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "finish",
        params: { id: "T-0001", summary: "summary", degraded_review: "degraded" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 finished", variant: "success" })
})

test("taskActions finishes a review task without a degraded reason", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "review" })],
        selects: ["finish"],
        confirms: [true],
        prompts: ["summary", ""],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "finish",
        params: { id: "T-0001", summary: "summary" },
    })
})

test("taskActions starts delivery for a review task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "review" })],
        selects: ["deliver"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "deliver",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 delivery started", variant: "success" })
})

test("taskActions refreshes delivery and reports its summary", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ delivery: { merged: false } })],
        selects: ["delivery"],
        commandResults: { delivery: { pull_request_number: 7, checks_state: "passing" } },
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Delivery #7 passing", variant: "default" })
})

test("taskActions refreshes delivery with empty defaults", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ delivery: { merged: false } })],
        selects: ["delivery"],
        commandResults: { delivery: null },
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Delivery  refreshed", variant: "default" })
})

test("taskActions records a delivery review", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ delivery: { merged: false } })],
        selects: ["delivery_review", "APPROVE"],
        prompts: ["reviewer", "summary"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "delivery_review",
        params: { id: "T-0001", verdict: "APPROVE", reviewer: "reviewer", summary: "summary" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 delivery review recorded", variant: "success" })
})

test("taskActions merges an unmerged delivery", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ delivery: { merged: false } })],
        selects: ["merge"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "merge_pr",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 merge requested", variant: "success" })
})

test("taskActions refines the title", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "title"], prompts: ["New title"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, title: "New title" })
})

test("taskActions refines an absent body through its editable default", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "body"], prompts: [""] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, body: "" })
})

test("taskActions refines acceptance criteria", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "acceptance"], prompts: ["Done"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, {
        id: "T-0001",
        ready: false,
        acceptance: "Done",
    })
})

test("taskActions refines touches from a comma list", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "touches"], prompts: [" plugin/gui, plugin/src "] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, {
        id: "T-0001",
        ready: false,
        touches: ["plugin/gui", "plugin/src"],
    })
})

test("taskActions refines the size", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "size", "M"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, size: "M" })
})

test("taskActions refines the risk", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "risk", "risky"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, risk: "risky" })
})

test("taskActions toggles verify_required", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "verify_required"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, {
        id: "T-0001",
        ready: false,
        verify_required: true,
    })
})

test("taskActions refines the priority as a number", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "priority"], prompts: ["5"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, priority: 5 })
})

test("taskActions refines the review count as a number", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "review_count"], prompts: ["3"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.params, { id: "T-0001", ready: false, review_count: 3 })
})

test("taskActions returns without refining when a number field is not numeric", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["refine", "priority"], prompts: ["nope"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.equal(
        harness.calls.command.some((call) => call.method === "refine"),
        false,
    )
})

test("taskActions adds a dependency", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["dep"], prompts: ["T-0009"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "dep",
        params: { id: "T-0001", depends_on: ["T-0009"] },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 dependency added", variant: "success" })
})

test("taskActions unblocks a blocked task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "blocked" })],
        selects: ["unblock"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "unblock",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 unblocked", variant: "success" })
})

test("taskActions retries a blocked task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "blocked" })],
        selects: ["retry"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "retry",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 retried", variant: "success" })
})

test("taskActions archives a terminal task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ status: "done" })],
        selects: ["archive"],
        prompts: ["reason"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "archive",
        params: { id: "T-0001", reason: "reason" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 archived", variant: "success" })
})

test("taskActions restores an archived task", async () => {
    // Arrange
    const harness = await readyHarness({
        tasks: [defaultTask({ archived_at: "2026-01-03T00:00:00Z" })],
        selects: ["restore"],
        confirms: [true],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "restore",
        params: { id: "T-0001" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "T-0001 restored", variant: "success" })
})

test("taskActions shows rules for a task using markdown", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { markdown: "# Rules" },
        selects: ["rules"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.alerts.at(-1), { title: "Rules for T-0001", body: "# Rules" })
})

test("taskActions shows a rules count fallback", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { count: 2 },
        selects: ["rules"],
    })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.alerts.at(-1), { title: "Rules for T-0001", body: "2 rules" })
})

test("taskActions shows zero rules when the result is null", async () => {
    // Arrange
    const harness = await readyHarness({ rulesResult: null, selects: ["rules"] })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.alerts.at(-1), { title: "Rules for T-0001", body: "0 rules" })
})

test("taskActions reports a missing task", async () => {
    // Arrange
    const harness = await readyHarness({ showResult: () => null })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Task T-0001 not found", variant: "error" })
})

test("taskActions reports show query failures", async () => {
    // Arrange
    const harness = await readyHarness({ queryErrors: { show: new Error("lookup failed") } })

    // Act
    await harness.controller.taskActions("T-0001")

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Task action failed: lookup failed",
        variant: "error",
    })
})

test("updateRule requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.updateRule({ id: "R-1", title: "Rule", text: "Text" })

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("updateRule prompts and dispatches rule_update", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["Updated", "New text"] })

    // Act
    await harness.controller.updateRule({ id: "R-1", title: "Rule", text: "Text" })

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_update",
        params: { id: "R-1", title: "Updated", text: "New text" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "R-1 updated.", variant: "success" })
    assert.equal(harness.calls.query.at(-1)?.method, "rules")
})

test("updateRule returns silently when a prompt is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: [null] })

    // Act
    await harness.controller.updateRule({ id: "R-1", title: "Rule", text: "Text" })

    // Assert
    assert.equal(harness.calls.command.length, 0)
    assert.equal(harness.calls.notify.length, 0)
})

test("updateRule reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Updated", "New text"],
        commandErrors: { rule_update: new Error("stale") },
    })

    // Act
    await harness.controller.updateRule({ id: "R-1", title: "Rule", text: "Text" })

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), { text: "stale", variant: "error" })
})

test("reviewRules requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("reviewRules shows not due when the status payload is null", async () => {
    // Arrange
    const harness = await readyHarness({ queryResults: { rules_review_status: null } })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Rules review", body: "Not due" }])
    assert.equal(harness.calls.confirms.length, 0)
})

test("reviewRules confirms and reports an already-open review task", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: true } },
        commandResults: { rules_review: { created: false, task_id: "T-0009" } },
        confirms: [true],
    })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.equal(harness.calls.confirms[0]?.body, "A rules review is due. Create or reuse its task?")
    assert.deepEqual(harness.calls.command.at(-1)?.method, "rules_review")
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Review task T-0009 already open",
        variant: "default",
    })
})

test("reviewRules confirms and reports a newly-created review task with its task id", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: true, task_id: "T-0004" } },
        commandResults: { rules_review: { created: true, task_id: "T-0004" } },
        confirms: [true],
    })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.equal(harness.calls.confirms[0]?.body, "A rules review is due (T-0004). Create or reuse its task?")
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Review task T-0004 created",
        variant: "success",
    })
})

test("reviewRules returns silently when confirmation is declined", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: true } },
        confirms: [false],
    })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.equal(harness.calls.command.length, 0)
    assert.equal(harness.calls.notify.length, 0)
})

test("reviewRules handles a null command result", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: true, task_id: "T-0004" } },
        commandResults: { rules_review: null },
        confirms: [true],
    })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Review task undefined already open",
        variant: "default",
    })
})

test("reviewRules reports status query failures", async () => {
    // Arrange
    const harness = await readyHarness({
        queryErrors: { rules_review_status: new Error("offline") },
    })

    // Act
    await harness.controller.reviewRules()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Rules review failed: offline",
        variant: "error",
    })
})

test("rulesMenu requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("rulesMenu lists rules markdown", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { markdown: "# Rules" },
        selects: ["list"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Project rules", body: "# Rules" }])
    assert.deepEqual(harness.calls.query.at(-1), {
        root: "/repo",
        method: "rules",
        params: { include_inactive: true },
    })
})

test("rulesMenu lists a rule count fallback", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { count: 2 },
        selects: ["list"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Project rules", body: "2 rules" }])
})

test("rulesMenu lists zero rules when the result is null", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: null,
        selects: ["list"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Project rules", body: "0 rules" }])
})

test("rulesMenu adds a rule", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Rule title", "Rule text"],
        selects: ["add", "convention", "should"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_add",
        params: { title: "Rule title", text: "Rule text", kind: "convention", severity: "should" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Rule added", variant: "success" })
})

test("rulesMenu offers canonical rule kinds and records a policy rule through the write port", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Policy title", "Policy text"],
        selects: ["add", "policy", "must"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.selects[0]?.options, [
        { value: "list", label: "List rules" },
        { value: "add", label: "Add rule" },
        { value: "update", label: "Update rule" },
        { value: "archive", label: "Archive rule" },
        { value: "review", label: "Periodic rules review status / create" },
    ])
    assert.deepEqual(harness.calls.selects[1]?.options, [
        { value: "requirement", label: "Requirement" },
        { value: "policy", label: "Policy" },
        { value: "convention", label: "Convention" },
        { value: "prevention", label: "Prevention" },
    ])
    assert.equal(
        harness.calls.selects.some((select) => select.options?.some((option) => option.value === "forbidden")),
        false,
    )
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_add",
        params: { title: "Policy title", text: "Policy text", kind: "policy", severity: "must" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Rule added", variant: "success" })
})

test("rulesMenu delegates review", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: false } },
        selects: ["review"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Rules review", body: "Not due" }])
})

test("rulesMenu archives a selected rule", async () => {
    // Arrange
    const harness = await readyHarness({
        rules: [{ id: "R-1", title: "Rule", text: "Text" }],
        selects: ["archive", "R-1"],
        confirms: [true],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_archive",
        params: { id: "R-1" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "R-1 archived", variant: "success" })
})

test("rulesMenu updates a selected rule", async () => {
    // Arrange
    const harness = await readyHarness({
        rules: [{ id: "R-1", title: "Rule", text: "Text" }],
        selects: ["update", "R-1"],
        prompts: ["Updated", "New text"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_update",
        params: { id: "R-1", title: "Updated", text: "New text" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "R-1 updated", variant: "success" })
})

test("rulesMenu updates a missing rule with empty defaults", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { rules: null },
        selects: ["update", "R-9"],
        prompts: ["New", "Text"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.equal(harness.calls.prompts[0]?.initial, undefined)
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rule_update",
        params: { id: "R-9", title: "New", text: "Text" },
    })
})

test("rulesMenu returns silently when the menu selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.equal(
        harness.calls.query.some((call) => call.method === "rules"),
        false,
    )
    assert.equal(harness.calls.notify.length, 0)
})

test("rulesMenu reports query failures", async () => {
    // Arrange
    const harness = await readyHarness({
        queryErrors: { rules: new Error("offline") },
        selects: ["list"],
    })

    // Act
    await harness.controller.rulesMenu()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Rules action failed: offline",
        variant: "error",
    })
})

test("fleetActions opens task actions from the open detail", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["task", "show"] })
    await harness.controller.openTask("T-0001")

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.selects[0]?.title, "Fleet actions")
    assert.equal(harness.calls.selects[1]?.title, "T-0001 · First task")
    assert.equal(harness.calls.selects[1]?.value, "show")
})

test("fleetActions opens task actions without an open detail", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["task", "show"] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.selects[1]?.title, "Task actions")
})

test("fleetActions delegates maintenance", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["maintenance", null] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.title, "Maintenance")
})

test("fleetActions delegates board sync", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["sync", null] })

    // Act
    await harness.controller.fleetActions()

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.title, "Board sync")
})

test("maintenanceMenu requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("maintenanceMenu delegates rules", async () => {
    // Arrange
    const harness = await readyHarness({
        rulesResult: { markdown: "# Rules" },
        selects: ["rules", "list"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Project rules", body: "# Rules" }])
})

test("maintenanceMenu runs a rules review", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { rules_review_status: { due: false } },
        selects: ["rules_review"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Rules review", body: "Not due" }])
})

test("maintenanceMenu completes a rules review", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["rules_complete"],
        confirms: [true],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "rules_review_complete",
        params: {},
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Rules review completed",
        variant: "success",
    })
})

test("maintenanceMenu lists postmortem markdown", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { postmortems: { markdown: "# PM" } },
        selects: ["postmortems", "list"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Postmortems", body: "# PM" }])
    assert.equal(
        harness.calls.query.some((call) => call.method === "board_tasks"),
        true,
    )
})

test("maintenanceMenu lists a postmortem count fallback", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { postmortems: { count: 2 } },
        selects: ["postmortems", "list"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Postmortems", body: "2 postmortems" }])
})

test("maintenanceMenu lists zero postmortems without a count", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["postmortems", "list"] })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.alerts, [{ title: "Postmortems", body: "0 postmortems" }])
})

test("maintenanceMenu adds a postmortem", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["postmortems", "add"],
        prompts: ["Outage", "Root cause", "Resolution"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "postmortem_add",
        params: { title: "Outage", root_cause: "Root cause", resolution: "Resolution" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Postmortem opened",
        variant: "success",
    })
})

test("maintenanceMenu shows a populated postmortem", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            postmortems: {
                postmortems: [
                    { id: "P-1", title: "Outage", status: "closed" },
                    { id: "P-2", title: "Other", status: "open" },
                ],
            },
            postmortem_show: {
                id: "P-1",
                title: "Outage",
                status: "closed",
                severity: "major",
                impact: "users",
                root_cause: "bug",
                detection: "test",
                resolution: "fix",
                prevention: "gate",
                rule_ids: ["R-1"],
                gate_task_ids: ["T-2"],
            },
        },
        selects: ["postmortems", "show", "P-1"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.title, "P-1 · Outage")
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("impact: users"), true)
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("rules: R-1"), true)
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("gates: T-2"), true)
})

test("maintenanceMenu shows a sparse postmortem with dash fallbacks", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { postmortems: null, postmortem_show: null },
        selects: ["postmortems", "show", "P-9"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("impact: —"), true)
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("rules: —"), true)
    assert.equal(harness.calls.alerts.at(-1)?.body?.includes("gates: —"), true)
})

test("maintenanceMenu closes an open postmortem and filters closed entries", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            postmortems: {
                postmortems: [
                    { id: "P-1", title: "Open", status: "open" },
                    { id: "P-2", title: "Closed", status: "closed" },
                ],
            },
        },
        selects: ["postmortems", "close", "P-1"],
        confirms: [true],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.selects.at(-1)?.options, [{ value: "P-1", label: "P-1 · Open" }])
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "postmortem_close",
        params: { id: "P-1" },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "P-1 closed", variant: "success" })
})

test("maintenanceMenu updates a closed postmortem", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            postmortems: {
                postmortems: [
                    {
                        id: "P-1",
                        title: "Outage",
                        status: "closed",
                        summary: "sum",
                        root_cause: "root",
                        resolution: "res",
                        prevention: "prev",
                    },
                ],
            },
        },
        selects: ["postmortems", "update", "P-1", "closed"],
        prompts: ["New", "New sum", "Root", "Resolution", "Prevention"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "postmortem_update",
        params: {
            id: "P-1",
            title: "New",
            summary: "New sum",
            status: "closed",
            root_cause: "Root",
            resolution: "Resolution",
            prevention: "Prevention",
        },
    })
    assert.deepEqual(harness.calls.notify.at(-1), { text: "P-1 updated", variant: "success" })
})

test("maintenanceMenu updates a monitoring postmortem", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            postmortems: {
                postmortems: [
                    {
                        id: "P-1",
                        title: "Outage",
                        status: "monitoring",
                        root_cause: "root",
                        resolution: "res",
                    },
                ],
            },
        },
        selects: ["postmortems", "update", "P-1", "monitoring"],
        prompts: ["Title", "Summary", "Root", "Resolution", "Prevention"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.equal(harness.calls.command.at(-1)?.method, "postmortem_update")
    assert.equal(harness.calls.command.at(-1)?.params?.status, "monitoring")
})

test("maintenanceMenu updates a missing postmortem with open defaults", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { postmortems: { postmortems: [] } },
        selects: ["postmortems", "update", "P-9", "open"],
        prompts: ["Title", "Summary", "Root", "Resolution", "Prevention"],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.equal(harness.calls.command.at(-1)?.params?.status, "open")
    assert.equal(harness.calls.prompts[0]?.initial, undefined)
})

test("maintenanceMenu runs a board review", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { board_review_status: { due: true, task_id: "T-3" } },
        commandResults: { board_review: { created: true, task_id: "T-3" } },
        selects: ["board_review"],
        confirms: [true],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1)?.method, "board_review")
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Review task T-3 created",
        variant: "success",
    })
})

test("maintenanceMenu completes a board review", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["board_complete"],
        confirms: [true],
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "board_review_complete",
        params: {},
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Board review completed",
        variant: "success",
    })
})

test("maintenanceMenu returns silently when the menu selection is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.equal(harness.calls.command.length, 0)
    assert.equal(harness.calls.notify.length, 0)
})

test("maintenanceMenu reports command failures", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["rules_complete"],
        confirms: [true],
        commandErrors: { rules_review_complete: new Error("offline") },
    })

    // Act
    await harness.controller.maintenanceMenu()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Maintenance action failed: offline",
        variant: "error",
    })
})

test("syncMenu requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
})

test("syncMenu shows configured status with state details", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: {
                    provider: "gitlab",
                    mode: "bidirectional",
                    enabled: true,
                    board: { owner: "org", repo: "repo", number: 12 },
                    import_new: true,
                    export_new: false,
                    close_remote_on_done: false,
                    conflict_policy: "skip",
                    mapping: { backlog: "Todo", ready: "Ready" },
                },
                link_count: 3,
                by_status: { open: 2 },
                state: { last_run_at: "2026-01-01", last_result: "ok", conflicts: 1 },
            },
        },
        selects: ["status"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("config: gitlab/bidirectional enabled=true"), true)
    assert.equal(body.includes("board: org/repo#12"), true)
    assert.equal(body.includes("mapping: backlog=Todo, ready=Ready"), true)
    assert.equal(body.includes("last: 2026-01-01 · ok"), true)
    assert.equal(body.includes("conflicts: 1"), true)
})

test("syncMenu shows missing status with empty defaults", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: { sync_status: null },
        selects: ["status"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("config: missing"), true)
    assert.equal(body.includes("board: —"), true)
    assert.equal(body.includes("mapping: —"), true)
    assert.equal(body.includes("last: never · —"), true)
})

test("syncMenu disables sync after confirmation", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["disable"],
        confirms: [true],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "sync_disable",
        params: {},
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Board sync disabled",
        variant: "success",
    })
})

test("syncMenu returns silently when disable is declined", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["disable"],
        confirms: [false],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.equal(
        harness.calls.command.some((call) => call.method === "sync_disable"),
        false,
    )
    assert.equal(harness.calls.notify.length, 0)
})

test("syncMenu runs a dry-run sync without confirmation", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["now", "true"],
        commandResults: { sync_now: null },
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "sync_now",
        params: { dry_run: true },
    })
    assert.deepEqual(harness.calls.confirms, [])
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "sync: +undefined pull undefined push undefined conflicts undefined",
        variant: "success",
    })
})

test("syncMenu applies sync now with conflict warnings", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["now", "false"],
        confirms: [true],
        commandResults: { sync_now: { imported: 1, pulled: 2, pushed: 3, conflicts: 2 } },
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "sync_now",
        params: { dry_run: false },
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "sync: +1 pull 2 push 3 conflicts 2",
        variant: "error",
    })
})

test("syncMenu returns silently when apply sync now is declined", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["now", "false"],
        confirms: [false],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.equal(
        harness.calls.command.some((call) => call.method === "sync_now"),
        false,
    )
    assert.equal(harness.calls.notify.length, 0)
})

test("syncMenu rejects a non-numeric project number before planning", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["plan", "github", "bidirectional", "true", "false", "false", "skip"],
        prompts: ["owner", "repo", "abc", "name", "Todo", "Todo", "In Progress", "In Review", "Blocked", "Done"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Board number must be numeric",
        variant: "error",
    })
    assert.equal(
        harness.calls.query.some((call) => call.method === "sync_plan"),
        false,
    )
})

test("syncMenu plans a full configuration with actions and warnings", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: {
                    provider: "gitlab",
                    mode: "import",
                    enabled: true,
                    board: { owner: "old", repo: "old", number: 5, name: "Old" },
                    import_new: false,
                    export_new: true,
                    close_remote_on_done: true,
                    conflict_policy: "block",
                    mapping: { backlog: "B", ready: null, doing: undefined },
                },
            },
            sync_plan: {
                board: { exists: true, name: "Remote", url: "u" },
                remote_count: 4,
                linked_count: 2,
                actions: [
                    { action: "import", task_id: "T-1", remote_id: "I-1" },
                    { action: "push", task_id: "T-2" },
                    { action: "skip", remote_id: "I-3" },
                    { action: "noop" },
                ],
                warnings: ["careful", "mind"],
            },
        },
        selects: ["plan", "gitlab", "import", "false", "true", "true", "block"],
        prompts: ["group", "project", "12", "Board", "B", "R", "D", "V", "K", "C"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("gitlab/import"), true)
    assert.equal(body.includes("board group/project#12 (Board)"), true)
    assert.equal(body.includes("board: Remote"), true)
    assert.equal(body.includes("warnings:\n- careful\n- mind"), true)
    assert.equal(harness.calls.query.at(-1)?.method, "sync_plan")
    assert.deepEqual(harness.calls.query.at(-1)?.params, {
        provider: "gitlab",
        mode: "import",
        board: { owner: "group", repo: "project", number: 12, name: "Board" },
        mapping: { backlog: "B", ready: "R", doing: "D", review: "V", blocked: "K", done: "C" },
        import_new: false,
        export_new: true,
        close_remote_on_done: true,
        conflict_policy: "block",
    })
})

test("board controller syncMenu hides raw board errors and warnings from the plan dialog", async () => {
    // Arrange
    const rawError = "session ses_abc123 at /Users/dev/project/.fleet/board.sqlite3"
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: { provider: "github", mode: "bidirectional", board: { name: "Delivery" } },
            },
            sync_plan: {
                board: { exists: true, name: "Delivery", error: rawError },
                remote_count: 1,
                linked_count: 0,
                actions: [],
                warnings: [rawError, "safe warning"],
            },
        },
        selects: ["plan", "github", "bidirectional", "true", "false", "false", "skip"],
        prompts: ["group", "project", "12", "Board", "B", "R", "D", "V", "K", "C"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("board: Delivery\n"), true)
    assert.equal(body.includes("warnings:\n- safe warning"), true)
    assert.equal(body.includes("ses_abc123"), false)
    assert.equal(body.includes("/Users/dev"), false)
    assert.equal(body.includes(".fleet"), false)
    assert.equal(body.includes("sqlite"), false)
    assert.equal(body.includes("- session"), false)
})

test("board controller syncMenu hides status-code diagnostics while preserving safe plan warnings", async () => {
    // Arrange
    const rawError = "sync failed: 401 Unauthorized"
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: { provider: "gitlab", mode: "bidirectional", board: { name: "Delivery" } },
            },
            sync_plan: {
                board: { exists: true, name: "Delivery", error: rawError },
                remote_count: 1,
                linked_count: 0,
                actions: [],
                warnings: [rawError, "503 Service Unavailable", "safe warning"],
            },
        },
        selects: ["plan", "gitlab", "bidirectional", "true", "false", "false", "skip"],
        prompts: ["group", "project", "12", "Board", "B", "R", "D", "V", "K", "C"],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("warnings:\n- safe warning"), true)
    assert.equal(body.includes("401"), false)
    assert.equal(body.includes("503"), false)
    assert.equal(body.includes("Unauthorized"), false)
    assert.equal(body.includes("Service Unavailable"), false)
})

test("syncMenu plans a sparse configuration with fallback labels", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: { provider: "github", mode: "export", board: {} },
            },
            sync_plan: {
                board: { exists: true, url: "https://example.test/board" },
                remote_count: 0,
                linked_count: 0,
                actions: [],
                warnings: [],
            },
        },
        selects: ["plan", "github", "export", "false", "true", "false", "skip"],
        prompts: ["", "", "", "", "", "", "", "", "", ""],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("board —"), true)
    assert.equal(body.includes("board: https://example.test/board"), true)
    assert.equal(body.includes("actions: none"), true)
    assert.equal(body.includes("warnings: none"), true)
})

test("syncMenu enables a planned configuration after confirmation", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: {
                    provider: "github",
                    mode: "bidirectional",
                    enabled: false,
                    board: { owner: "o" },
                    import_new: true,
                    export_new: true,
                    close_remote_on_done: false,
                    conflict_policy: "skip",
                },
            },
            sync_plan: {
                board: { exists: true, error: "oops" },
                remote_count: 1,
                linked_count: 1,
                actions: [
                    { action: "import", task_id: "T-1" },
                    { action: "push", remote_id: "I-2" },
                ],
                warnings: ["warn"],
            },
        },
        selects: ["enable", "github", "bidirectional", "true", "true", "true", "block"],
        prompts: ["o", "", "", "", "", "", "", "", "", ""],
        confirms: [true],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.command.at(-1), {
        root: "/repo",
        method: "sync_enable",
        params: {
            provider: "github",
            mode: "bidirectional",
            board: { owner: "o" },
            mapping: { backlog: "", ready: "", doing: "", review: "", blocked: "", done: "" },
            import_new: true,
            export_new: true,
            close_remote_on_done: true,
            conflict_policy: "block",
            confirmed: true,
        },
    })
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Board sync enabled",
        variant: "success",
    })
    assert.equal(
        harness.calls.query.some((call) => call.method === "board_tasks"),
        true,
    )
})

test("syncMenu refuses to enable when the planned board is missing", async () => {
    // Arrange
    const harness = await readyHarness({
        queryResults: {
            sync_status: {
                config_exists: true,
                config: {
                    provider: "github",
                    mode: "weird",
                    board: { owner: "o" },
                },
            },
            sync_plan: null,
        },
        selects: ["enable", "github", "bidirectional", "true", "false", "true", "skip"],
        prompts: ["o", "", "", "", "", "", "", "", "", ""],
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    const body = harness.calls.alerts.at(-1)?.body ?? ""
    assert.equal(body.includes("The board is missing; sync was not enabled."), true)
    assert.equal(
        harness.calls.command.some((call) => call.method === "sync_enable"),
        false,
    )
})

test("syncMenu returns silently when the action menu is cancelled", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [null] })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.equal(harness.calls.notify.length, 0)
    assert.equal(harness.calls.command.length, 0)
})

test("syncMenu reports status query failures", async () => {
    // Arrange
    const harness = await readyHarness({
        queryErrors: { sync_status: new Error("offline") },
    })

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.deepEqual(harness.calls.notify.at(-1), {
        text: "Sync action failed: offline",
        variant: "error",
    })
})

test("syncMenu reuses a stored draft across menu openings", async () => {
    // Arrange
    const selects = [
        "plan",
        "github",
        "bidirectional",
        "true",
        "false",
        "false",
        "skip",
        "plan",
        "gitlab",
        "export",
        "false",
        "true",
        "true",
        "block",
    ]
    const prompts = [
        "first",
        "repo",
        "1",
        "Name",
        "a",
        "b",
        "c",
        "d",
        "e",
        "f",
        "second",
        "repo2",
        "2",
        "Name2",
        "g",
        "h",
        "i",
        "j",
        "k",
        "l",
    ]
    const harness = await readyHarness({
        queryResults: {
            sync_status: { config_exists: false },
            sync_plan: { board: { exists: true }, remote_count: 0, linked_count: 0 },
        },
        selects,
        prompts,
    })
    await harness.controller.syncMenu()
    harness.calls.query.length = 0

    // Act
    await harness.controller.syncMenu()

    // Assert
    assert.equal(
        harness.calls.query.some((call) => call.method === "sync_plan"),
        true,
    )
})

test("chooseBoardTags requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.chooseBoardTags()

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.prompts.length, 0)
})

test("chooseColumnTags requires a workspace", async () => {
    // Arrange
    const harness = createBoardHarness()

    // Act
    await harness.controller.chooseColumnTags("ready")

    // Assert
    assert.deepEqual(harness.calls.notify, [{ text: "no workspace folder is available", variant: "error" }])
    assert.equal(harness.calls.prompts.length, 0)
})

test("chooseBoardTags prompts for tags and applies parsed board tags without a server call", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["#GUI, bug  core"] })
    const queriesBefore = harness.calls.query.length
    const commandsBefore = harness.calls.command.length

    // Act
    const state = await harness.controller.chooseBoardTags()

    // Assert
    assert.deepEqual(harness.calls.prompts.at(-1), {
        title: "Filter by tags",
        placeholder: "tags, separated by spaces or commas",
    })
    assert.deepEqual(state.tagFilters, { board: ["gui", "bug", "core"], lanes: {} })
    assert.equal(harness.calls.query.length, queriesBefore)
    assert.equal(harness.calls.command.length, commandsBefore)
})

test("chooseBoardTags keeps the current filters when the prompt is cancelled", async () => {
    // Arrange
    const existing = { board: ["gui"], lanes: { ready: ["core"] } }
    const harness = await readyHarness({
        prompts: [null],
        initialStateOverrides: { tagFilters: existing },
    })
    const publishedBefore = harness.calls.states.length

    // Act
    const state = await harness.controller.chooseBoardTags()

    // Assert
    assert.deepEqual(state.tagFilters, existing)
    assert.equal(harness.calls.states.length, publishedBefore)
})

test("chooseBoardTags clears board tags while keeping column tags for empty input", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: [""],
        initialStateOverrides: { tagFilters: { board: ["gui"], lanes: { ready: ["core"] } } },
    })

    // Act
    const state = await harness.controller.chooseBoardTags()

    // Assert
    assert.deepEqual(state.tagFilters, { board: [], lanes: { ready: ["core"] } })
})

test("chooseColumnTags scopes parsed tags to one column and keeps board and other columns", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: ["Core, #BUG"],
        initialStateOverrides: { tagFilters: { board: ["gui"], lanes: { doing: ["other"] } } },
    })
    const queriesBefore = harness.calls.query.length
    const commandsBefore = harness.calls.command.length

    // Act
    const state = await harness.controller.chooseColumnTags("ready")

    // Assert
    assert.deepEqual(harness.calls.prompts.at(-1), {
        title: "Filter Ready by tags",
        placeholder: "tags, separated by spaces or commas",
    })
    assert.deepEqual(state.tagFilters, {
        board: ["gui"],
        lanes: { doing: ["other"], ready: ["core", "bug"] },
    })
    assert.equal(harness.calls.query.length, queriesBefore)
    assert.equal(harness.calls.command.length, commandsBefore)
})

test("chooseColumnTags falls back to the raw column id in the prompt title", async () => {
    // Arrange
    const harness = await readyHarness({ prompts: ["ops"] })

    // Act
    const state = await harness.controller.chooseColumnTags("custom")

    // Assert
    assert.equal(harness.calls.prompts.at(-1)?.title, "Filter custom by tags")
    assert.deepEqual(state.tagFilters, { board: [], lanes: { custom: ["ops"] } })
})

test("chooseColumnTags keeps the current filters when the prompt is cancelled", async () => {
    // Arrange
    const existing = { board: ["gui"], lanes: { ready: ["core"] } }
    const harness = await readyHarness({
        prompts: [undefined],
        initialStateOverrides: { tagFilters: existing },
    })
    const publishedBefore = harness.calls.states.length

    // Act
    const state = await harness.controller.chooseColumnTags("ready")

    // Assert
    assert.deepEqual(state.tagFilters, existing)
    assert.equal(harness.calls.states.length, publishedBefore)
})

test("chooseColumnTags clears one column tag filter for empty input and keeps the rest", async () => {
    // Arrange
    const harness = await readyHarness({
        prompts: [""],
        initialStateOverrides: { tagFilters: { board: ["gui"], lanes: { ready: ["core"], doing: ["other"] } } },
    })

    // Act
    const state = await harness.controller.chooseColumnTags("ready")

    // Assert
    assert.deepEqual(state.tagFilters, { board: ["gui"], lanes: { doing: ["other"] } })
})

test("tag filters survive a column sort change", async () => {
    // Arrange
    const tagFilters = { board: ["gui"], lanes: { ready: ["bug"] } }
    const harness = await readyHarness({
        selects: ["priority"],
        initialStateOverrides: { tagFilters },
    })

    // Act
    const state = await harness.controller.chooseSort("ready")

    // Assert
    assert.equal(state.sort.columns.ready?.key, "priority")
    assert.deepEqual(state.tagFilters, tagFilters)
})

test("tag filters survive toggling sort synchronization", async () => {
    // Arrange
    const tagFilters = { board: ["gui"], lanes: { ready: ["bug"] } }
    const harness = await readyHarness({ initialStateOverrides: { tagFilters } })

    // Act
    const state = harness.controller.toggleSync()

    // Assert
    assert.equal(state.sort.sync, false)
    assert.deepEqual(state.tagFilters, tagFilters)
})

test("tag filters survive a board refresh", async () => {
    // Arrange
    const tagFilters = { board: ["gui"], lanes: { ready: ["bug"] } }
    const harness = await readyHarness({ initialStateOverrides: { tagFilters } })

    // Act
    const state = await harness.controller.refresh("/repo")

    // Assert
    assert.equal(state.loaded, true)
    assert.deepEqual(state.tagFilters, tagFilters)
})

function zeroWrites(harness: ReturnType<typeof createBoardHarness>): boolean {
    return (
        harness.calls.query.length === 0 &&
        harness.calls.command.length === 0 &&
        harness.calls.tick.length === 0 &&
        harness.calls.pause.length === 0 &&
        harness.calls.resume.length === 0 &&
        harness.calls.restartLoop.length === 0 &&
        harness.calls.ensure.length === 0 &&
        harness.calls.openSide.length === 0 &&
        harness.calls.openPopup.length === 0
    )
}

function clearCalls(harness: ReturnType<typeof createBoardHarness>): void {
    harness.calls.query.length = 0
    harness.calls.command.length = 0
    harness.calls.tick.length = 0
    harness.calls.pause.length = 0
    harness.calls.resume.length = 0
    harness.calls.restartLoop.length = 0
    harness.calls.ensure.length = 0
    harness.calls.openSide.length = 0
    harness.calls.openPopup.length = 0
}

test("setDisplayView switches between list and board in controller memory with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const state = harness.controller.setDisplayView("board")

    // Assert
    assert.equal(state.displayView, "board")
    assert.equal(zeroWrites(harness), true)
})

test("setLane selects and toggles a lane filter with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const selected = harness.controller.setLane("ready")

    // Assert
    assert.equal(selected.lane, "ready")
    assert.equal(zeroWrites(harness), true)
})

test("setLane on the active lane clears it with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { lane: "ready" } })
    clearCalls(harness)

    // Act
    const state = harness.controller.setLane("ready")

    // Assert
    assert.equal(state.lane, "")
    assert.equal(zeroWrites(harness), true)
})

test("setLane ignores unknown lanes with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { lane: "ready" } })
    clearCalls(harness)

    // Act
    const state = harness.controller.setLane("custom")

    // Assert
    assert.equal(state.lane, "")
    assert.equal(zeroWrites(harness), true)
})

test("toggleGroup collapses and expands done with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const collapsed = harness.controller.toggleGroup("done")

    // Assert
    assert.equal(collapsed.collapsed?.includes("done"), false)
    assert.equal(zeroWrites(harness), true)
})

test("toggleGroup expands done with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { collapsed: [] } })
    clearCalls(harness)

    // Act
    const state = harness.controller.toggleGroup("done")

    // Assert
    assert.equal(state.collapsed?.includes("done"), true)
    assert.equal(zeroWrites(harness), true)
})

test("toggleGroup ignores unknown columns with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const state = harness.controller.toggleGroup("custom")

    // Assert
    assert.deepEqual(state.collapsed, ["done", "cancelled"])
    assert.equal(zeroWrites(harness), true)
})

test("setDetailTab switches the open detail tab with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    clearCalls(harness)

    // Act
    const state = harness.controller.setDetailTab("files")

    // Assert
    assert.equal(state.detailTab, "files")
    assert.equal(zeroWrites(harness), true)
})

test("clearFilter clears query, tags, risk, and lane with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({
        initialStateOverrides: {
            filter: "worker",
            tagFilters: { board: ["gui"], lanes: { ready: ["core"] } },
            riskFilter: true,
            lane: "ready",
        },
    })
    clearCalls(harness)

    // Act
    const state = harness.controller.clearFilter()

    // Assert
    assert.equal(state.filter, "")
    assert.deepEqual(state.tagFilters, { board: [], lanes: {} })
    assert.equal(state.riskFilter, false)
    assert.equal(state.lane, "")
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu Risky only toggles the risk filter with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["risky"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.title, "Filter")
    assert.equal(state.riskFilter, true)
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu Clear filters resets in-memory filters with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["clear"],
        initialStateOverrides: { filter: "worker", riskFilter: true },
    })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.equal(state.filter, "")
    assert.equal(state.riskFilter, false)
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu Clear filters includes lane-only tag filters and clears them", async () => {
    // Arrange
    const tagFilters = { board: [], lanes: { ready: ["core"] } }
    const harness = await readyHarness({ selects: ["clear"], initialStateOverrides: { tagFilters } })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.deepEqual(
        harness.calls.selects[0]?.options.map((option) => option.label),
        ["Tags… (active)", "Risky only", "Clear filters"],
    )
    assert.deepEqual(state.tagFilters, { board: [], lanes: {} })
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu cancel keeps filters with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [undefined], initialStateOverrides: { riskFilter: true } })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.equal(state.riskFilter, true)
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu Tags prompts for tags and keeps zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["tags"], prompts: ["core ui"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.deepEqual(state.tagFilters?.board, ["core", "ui"])
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu applies a sort key with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["priority"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.equal(state.sort.active?.key, "priority")
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu reverse flips the direction with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["reverse"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.equal(state.sort.active?.direction, "asc")
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu link toggles sync with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["link"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.equal(state.sort.sync, false)
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu cancel keeps the sort with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [undefined] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.equal(state.sort.active?.key, "updated")
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu applies topological sort with fixed ascending direction and zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["topological"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.deepEqual(state.sort.active, { key: "topological", direction: "asc" })
    assert.deepEqual(state.sort.columns.ready, { key: "topological", direction: "asc" })
    assert.equal(
        harness.calls.selects.at(-1)?.options.some((option) => option.label === "Topological sort"),
        true,
    )
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu omits the reverse option while topological sort is active", async () => {
    // Arrange
    const topological = { key: "topological", direction: "asc" as const }
    const harness = await readyHarness({
        selects: [undefined],
        initialStateOverrides: {
            sort: { sync: true, active: topological, columns: { ready: topological, backlog: topological } },
        },
    })
    clearCalls(harness)

    // Act
    await harness.controller.sortMenu()

    // Assert
    const labels = harness.calls.selects.at(-1)?.options.map((option) => option.label) ?? []
    assert.equal(
        labels.some((label) => label.startsWith("Reverse direction")),
        false,
    )
    assert.equal(
        labels.some((label) => label.startsWith("Topological sort ✓")),
        true,
    )
    assert.equal(zeroWrites(harness), true)
})

test("chooseSort applies topological sort with fixed ascending direction and zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["topological"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.chooseSort("ready")

    // Assert
    assert.deepEqual(state.sort.active, { key: "topological", direction: "asc" })
    assert.equal(zeroWrites(harness), true)
})

test("flipSort is a no-op for topological sort with zero bridge calls", async () => {
    // Arrange
    const topological = { key: "topological", direction: "asc" as const }
    const harness = await readyHarness({
        initialStateOverrides: {
            sort: { sync: true, active: topological, columns: { ready: topological, backlog: topological } },
        },
    })
    clearCalls(harness)

    // Act
    const state = harness.controller.flipSort("ready")

    // Assert
    assert.deepEqual(state.sort.active, topological)
    assert.deepEqual(state.sort.columns.ready, topological)
    assert.equal(zeroWrites(harness), true)
})

test("switching from topological to a standard sort makes zero bridge calls", async () => {
    // Arrange
    const topological = { key: "topological", direction: "asc" as const }
    const harness = await readyHarness({
        selects: ["priority"],
        initialStateOverrides: {
            sort: { sync: true, active: topological, columns: { ready: topological, backlog: topological } },
        },
    })
    clearCalls(harness)

    // Act
    const state = await harness.controller.sortMenu()

    // Assert
    assert.deepEqual(state.sort.active, { key: "priority", direction: "desc" })
    assert.equal(zeroWrites(harness), true)
})

test("showLoad alerts board details with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    await harness.controller.showLoad()

    // Assert
    const alert = harness.calls.alerts.at(-1)
    assert.equal(alert?.title, "Board details")
    assert.match(String(alert?.body), /Workspace: \/repo/)
    assert.equal(zeroWrites(harness), true)
})

test("showLoad alerts without status with zero bridge calls", async () => {
    // Arrange
    const harness = createBoardHarness()
    clearCalls(harness)

    // Act
    await harness.controller.showLoad()

    // Assert
    assert.equal(harness.calls.alerts.at(-1)?.body, "No board status available yet.")
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu Run tick parents the tick to the menu session", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["tick"] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true, parent: "ses_main" } }])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "tick started", variant: "success" })
    assert.equal(harness.calls.command.length, 0)
})

test("loopMenu Run tick falls back to the focused session when the menu session has no id", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["tick"],
        initialStateOverrides: { sessionId: "ses_focus" },
    })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.tick, [{ root: "/repo", options: { force: true, parent: "ses_focus" } }])
})

test("loopMenu shows canonical Fleet loop labels and dispatches nothing on cancel", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [undefined] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.selects, [
        {
            title: "Fleet loop",
            options: [
                { value: "tick", label: "Run tick" },
                { value: "pause", label: "Pause Fleet loop" },
                { value: "restart", label: "Restart Fleet loop…" },
                { value: "open", label: "Open Fleet loop" },
            ],
        },
    ])
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu Pause dispatches the existing pause command", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["pause"] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.pause, ["/repo"])
    assert.deepEqual(harness.calls.notify.at(-1), { text: "Auto ticks paused.", variant: "success" })
})

test("loopMenu Open opens the existing Fleet loop with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["open"] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.tabs, ["ses_child"])
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu Restart cancel makes zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["restart"], confirms: [false] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.confirms.at(-1), {
        title: "Restart Fleet loop",
        body: "The Fleet loop is replaced. Tasks stay where they are.",
    })
    assert.equal(harness.calls.restartLoop.length, 0)
    assert.equal(harness.calls.query.length, 0)
    assert.equal(harness.calls.command.length, 0)
})

test("loopMenu Restart confirmation dispatches the existing restart command", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["restart"], confirms: [true] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(harness.calls.restartLoop, [
        { root: "/repo", options: { expectedSession: "ses_child", parent: "ses_main" } },
    ])
})

test("loopMenu is ignored while restarting", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ restartGate: gate.promise })
    const pending = harness.controller.restartLoop({ id: "ses_main", directory: "/repo" })
    await flush()
    clearCalls(harness)
    harness.calls.selects.length = 0

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(harness.calls.selects.length, 0)
    assert.equal(zeroWrites(harness), true)
    gate.resolve()
    await pending
})

test("loopMenu is ignored while busy", async () => {
    // Arrange
    const gate = deferred<void>()
    const harness = await readyHarness({ tickGate: gate.promise })
    const pending = harness.controller.runTick()
    await flush()
    clearCalls(harness)
    harness.calls.selects.length = 0

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(harness.calls.selects.length, 0)
    assert.equal(zeroWrites(harness), true)
    gate.resolve()
    await pending
})

test("loopMenu offers only Open Fleet loop before the board is initialized", async () => {
    // Arrange
    const harness = await readyHarness({ initialized: false, selects: [undefined] })
    clearCalls(harness)
    harness.calls.selects.length = 0

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(
        harness.calls.selects.map((call) => call.options),
        [[{ value: "open", label: "Open Fleet loop" }]],
    )
    assert.equal(zeroWrites(harness), true)
})

test("stepDetail stops at the selected lane boundary with zero bridge calls", async () => {
    // Arrange
    const tasks = [
        defaultTask({ id: "T-0001", title: "Ready task", status: "ready" }),
        defaultTask({ id: "T-0002", title: "Doing task", status: "doing" }),
    ]
    const harness = await readyHarness({ tasks, initialStateOverrides: { lane: "ready" } })
    await harness.controller.openTask("T-0001")
    clearCalls(harness)

    // Act
    const state = await harness.controller.stepDetail("next")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu ignores an unavailable action before the board is initialized", async () => {
    // Arrange
    const harness = await readyHarness({ initialized: false, selects: ["tick"] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(harness.calls.selects.length, 1)
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu cancel keeps the loop untouched with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: [undefined] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(zeroWrites(harness), true)
})

test("stepDetail next opens the adjacent task through the existing show query", async () => {
    // Arrange
    const tasks = [
        defaultTask({ id: "T-0001", updated_at: "2026-01-04T00:00:00Z" }),
        defaultTask({ id: "T-0002", title: "Second", updated_at: "2026-01-03T00:00:00Z" }),
    ]
    const harness = await readyHarness({ tasks })
    await harness.controller.openTask("T-0001")
    clearCalls(harness)

    // Act
    const state = await harness.controller.stepDetail("next")

    // Assert
    assert.equal(state.detail.id, "T-0002")
    assert.deepEqual(
        harness.calls.query.map((call) => ({ method: call.method, params: call.params })),
        [{ method: "show", params: { id: "T-0002", reviews: true } }],
    )
    assert.equal(harness.calls.command.length, 0)
})

test("stepDetail prev at the first task makes zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    clearCalls(harness)

    // Act
    const state = await harness.controller.stepDetail("prev")

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(zeroWrites(harness), true)
})

test("setFilter accepts a string query", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const state = harness.controller.setFilter("worker")

    // Assert
    assert.equal(state.filter, "worker")
    assert.equal(zeroWrites(harness), true)
})

test("stepDetail without an open task makes zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const state = await harness.controller.stepDetail("next")

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(zeroWrites(harness), true)
})

test("stepDetail ignores an open task missing from the current order with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-9999")
    clearCalls(harness)

    // Act
    const state = await harness.controller.stepDetail("next")

    // Assert
    assert.equal(state.detail.id, "T-9999")
    assert.equal(zeroWrites(harness), true)
})

test("setFilter treats non-string input as an empty query", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { filter: "worker" } })
    clearCalls(harness)

    // Act
    const state = harness.controller.setFilter(42)

    // Assert
    assert.equal(state.filter, "")
    assert.equal(zeroWrites(harness), true)
})

test("setDisplayView falls back to list for unknown modes with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { displayView: "board" } })
    clearCalls(harness)

    // Act
    const state = harness.controller.setDisplayView("grid")

    // Assert
    assert.equal(state.displayView, "list")
    assert.equal(zeroWrites(harness), true)
})

test("toggleGroup uses the default collapsed lanes when state is missing", async () => {
    // Arrange
    const harness = await readyHarness({ initialStateOverrides: { collapsed: undefined as never } })
    clearCalls(harness)

    // Act
    const state = harness.controller.toggleGroup("ready")

    // Assert
    assert.deepEqual(state.collapsed, ["done", "cancelled", "ready"])
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu marks active tags in the offered options", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: [undefined],
        initialStateOverrides: { tagFilters: { board: ["gui"], lanes: {} } },
    })
    clearCalls(harness)

    // Act
    await harness.controller.filterMenu()

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.options?.[0]?.label, "Tags… (active)")
    assert.equal(zeroWrites(harness), true)
})

test("filterMenu ignores an unknown choice with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["other"] })
    clearCalls(harness)

    // Act
    const state = await harness.controller.filterMenu()

    // Assert
    assert.equal(state.filter, "")
    assert.equal(zeroWrites(harness), true)
})

test("sortMenu labels the default order when no active sort exists", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: [undefined],
        initialStateOverrides: { sort: { sync: true, columns: {}, active: undefined } },
    })
    clearCalls(harness)

    // Act
    await harness.controller.sortMenu()

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.title, "Sort · Default order")
    assert.equal(zeroWrites(harness), true)
})

test("showLoad reports when no workspace directory is available", async () => {
    // Arrange
    const harness = createBoardHarness({
        initialStateOverrides: {
            status: { paused: false, counts: { ready: 0 }, wip: { load: 0, max_load: 1 } },
        },
    })
    clearCalls(harness)

    // Act
    await harness.controller.showLoad()

    // Assert
    assert.match(String(harness.calls.alerts.at(-1)?.body), /No workspace/)
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu offers Resume when the Fleet loop is paused", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: [undefined],
        status: { paused: true, counts: {} },
    })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(harness.calls.selects.at(-1)?.options?.[1]?.label, "Resume Fleet loop")
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu ignores an unknown choice with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness({ selects: ["other"] })
    clearCalls(harness)

    // Act
    await harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(zeroWrites(harness), true)
})

test("loopMenu restart propagates an unexpected confirmation failure", async () => {
    // Arrange
    const harness = await readyHarness({
        selects: ["restart"],
        confirmError: new Error("confirm failed"),
    })
    clearCalls(harness)

    // Act
    const pending = harness.controller.loopMenu({ id: "ses_main", directory: "/repo" })

    // Assert
    await assert.rejects(pending, /confirm failed/)
    assert.equal(harness.calls.restartLoop.length, 0)
})

test("jumpDetail ignores an out-of-range history index with zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    await harness.controller.openTask("T-0001")
    clearCalls(harness)

    // Act
    const state = await harness.controller.jumpDetail("T-0001", -1)

    // Assert
    assert.equal(state.detail.id, "T-0001")
    assert.equal(zeroWrites(harness), true)
})

test("refreshDetail without an open task makes zero bridge calls", async () => {
    // Arrange
    const harness = await readyHarness()
    clearCalls(harness)

    // Act
    const state = await harness.controller.refreshDetail()

    // Assert
    assert.equal(state.detail.id, "")
    assert.equal(zeroWrites(harness), true)
})
