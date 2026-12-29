import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import {
    loadPsychoscript,
    psychoscriptPath,
    type ShellCommandPort,
    type ShellController,
    type ShellModule,
    type ShellQueryPort,
    type ShellState,
} from "./support/psychoscript.ts"

// State-based unit tests and collaboration tests for the panel shell. Pure
// state transitions and panel models are asserted directly from fixed inputs;
// controller tests drive the shell through its narrow owned bridge and
// onChange ports and never mock unowned host types.

type ShellModuleWithCopyPolicy = Omit<ShellModule, "createShellController"> & {
    createShellController(ports?: {
        bridge?: { query?: ShellQueryPort; command?: ShellCommandPort }
        onChange?: (state: ShellState) => void
        publicText?: (raw: unknown, fallback: string) => string
    }): ShellController
}

const shellModule = loadPsychoscript<ShellModuleWithCopyPolicy>(psychoscriptPath("shell.js"))
const copyModule = loadPsychoscript<{ publicText(raw: unknown, fallback: string): string }>(
    psychoscriptPath("board-model.js"),
)

function readyState(overrides: Partial<ShellState> = {}): ShellState {
    return {
        phase: "ready",
        directory: "/repo",
        initialized: true,
        loop: { paused: false, ticks: 3 },
        notice: "",
        error: "",
        busy: false,
        version: 2,
        ...overrides,
    }
}

function deferred<T>() {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((resolvePromise, rejectPromise) => {
        resolve = resolvePromise
        reject = rejectPromise
    })
    return { promise, resolve, reject }
}

type BridgeRecorder = {
    calls: Array<{ port: "query" | "command"; method: string; args: unknown[] }>
    bridge: { query: ShellQueryPort; command: ShellCommandPort }
}

function bridgeRecorder(
    overrides: {
        ensure?: ShellCommandPort["ensure"]
        loop?: ShellQueryPort["loop"]
        tick?: ShellCommandPort["tick"]
        pause?: ShellCommandPort["pause"]
        resume?: ShellCommandPort["resume"]
    } = {},
): BridgeRecorder {
    const calls: BridgeRecorder["calls"] = []
    return {
        calls,
        bridge: {
            query: {
                async loop(root) {
                    calls.push({ port: "query", method: "loop", args: [root] })
                    if (overrides.loop) return await overrides.loop(root)
                    return { paused: false, ticks: 3 }
                },
            },
            command: {
                async ensure(root) {
                    calls.push({ port: "command", method: "ensure", args: [root] })
                    if (overrides.ensure) return await overrides.ensure(root)
                    return { initialized: true }
                },
                async tick(root, options) {
                    calls.push({ port: "command", method: "tick", args: [root, options] })
                    if (overrides.tick) return await overrides.tick(root, options)
                    return { started: true, session: "ses_loop" }
                },
                async pause(root) {
                    calls.push({ port: "command", method: "pause", args: [root] })
                    if (overrides.pause) return await overrides.pause(root)
                    return { paused: true }
                },
                async resume(root) {
                    calls.push({ port: "command", method: "resume", args: [root] })
                    if (overrides.resume) return await overrides.resume(root)
                    return { paused: false }
                },
            },
        },
    }
}

async function readyController(
    recorder = bridgeRecorder(),
): Promise<{ controller: ShellController; recorder: BridgeRecorder; snapshots: ShellState[] }> {
    const snapshots: ShellState[] = []
    const controller = shellModule.createShellController(
        Object.assign(
            {
                bridge: recorder.bridge,
                onChange: (state: ShellState) => {
                    snapshots.push(state)
                },
            },
            { publicText: copyModule.publicText },
        ),
    )
    await controller.refresh("/repo")
    snapshots.length = 0
    recorder.calls.length = 0
    return { controller, recorder, snapshots }
}

// ---------------------------------------------------------------------------
// State-based panel model tests
// ---------------------------------------------------------------------------

test("the initial shell state is idle with no workspace data", () => {
    // Act
    const state = shellModule.initialShellState()

    // Assert
    assert.deepEqual(state, {
        phase: "idle",
        directory: "",
        initialized: false,
        loop: null,
        notice: "",
        error: "",
        busy: false,
        version: 0,
    })
})

test("the idle panel prompts for a session and cannot act", () => {
    // Arrange
    const state = shellModule.initialShellState()

    // Act
    const model = shellModule.panelModel(state, 4)

    // Assert
    assert.deepEqual(model, {
        version: "0:4",
        lines: [{ key: "status", text: "Open a session to inspect the fleet board.", color: "text-weak" }],
        busy: false,
        canAct: false,
    })
})

test("the loading panel shows a loading status", () => {
    // Arrange
    const state = readyState({ phase: "loading", directory: "", initialized: false, loop: null })

    // Act
    const model = shellModule.panelModel(state, 0)

    // Assert
    assert.equal(model.lines[0]?.text, "Loading fleet…")
    assert.equal(model.lines[0]?.color, "text-weak")
})

test("the error panel shows the failure in the status line without duplicating it", () => {
    // Arrange
    const state = readyState({ phase: "error", initialized: false, loop: null, error: "server offline" })

    // Act
    const model = shellModule.panelModel(state, 1)

    // Assert
    assert.deepEqual(model.lines, [{ key: "status", text: "server offline", color: "status-danger" }])
})

test("the ready panel reports an initialized fleet with its loop state", () => {
    // Arrange
    const state = readyState({ loop: { paused: true, ticks: 7 } })

    // Act
    const model = shellModule.panelModel(state, 2)

    // Assert
    assert.equal(model.version, "2:2")
    assert.equal(model.canAct, true)
    assert.deepEqual(model.lines, [
        { key: "status", text: "Fleet board ready.", color: "text-weak" },
        { key: "loop", text: "Loop: paused, 7 ticks", color: "text-weak" },
    ])
})

test("the ready panel reports an uninitialized workspace and a running loop", () => {
    // Arrange
    const state = readyState({
        initialized: false,
        loop: { paused: false, ticks: 0 },
        notice: "tick started",
    })

    // Act
    const model = shellModule.panelModel(state, 3)

    // Assert
    assert.deepEqual(model.lines, [
        {
            key: "status",
            text: "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.",
            color: "text-weak",
        },
        { key: "loop", text: "Loop: running, 0 ticks", color: "text-weak" },
        { key: "notice", text: "tick started", color: "text-weak" },
    ])
})

test("an action error on a ready panel is shown as a separate error line", () => {
    // Arrange
    const state = readyState({ loop: null, error: "command failed" })

    // Act
    const model = shellModule.panelModel(state, 0)

    // Assert
    assert.deepEqual(model.lines, [
        { key: "status", text: "Fleet board ready.", color: "text-weak" },
        { key: "error", text: "command failed", color: "status-danger" },
    ])
})

test("a busy panel disables actions even when a workspace is selected", () => {
    // Arrange
    const state = readyState({ busy: true, loop: null })

    // Act
    const model = shellModule.panelModel(state, 0)

    // Assert
    assert.equal(model.busy, true)
    assert.equal(model.canAct, false)
})

test("a non-busy panel without a directory cannot act", () => {
    // Arrange
    const state = readyState({ directory: "", loop: null })

    // Act
    const model = shellModule.panelModel(state, 0)

    // Assert
    assert.equal(model.busy, false)
    assert.equal(model.canAct, false)
})

// ---------------------------------------------------------------------------
// Collaboration tests through the owned bridge and onChange ports
// ---------------------------------------------------------------------------

const REQUIRED_PORTS_MESSAGE = /requires bridge query\/command ports, an onChange callback, and a publicText policy/

test("the controller requires ports with an onChange callback", () => {
    // Arrange
    const shell = shellModule

    // Act
    const create = () => shell.createShellController()

    // Assert
    assert.throws(create, REQUIRED_PORTS_MESSAGE)
})

test("the controller requires an onChange callback", () => {
    // Arrange
    const recorder = bridgeRecorder()

    // Act
    const create = () =>
        shellModule.createShellController({ bridge: recorder.bridge, publicText: copyModule.publicText })

    // Assert
    assert.throws(create, REQUIRED_PORTS_MESSAGE)
})

test("the controller requires a bridge port", () => {
    // Arrange
    const ports = { onChange: () => {}, publicText: copyModule.publicText }

    // Act
    const create = () => shellModule.createShellController(ports)

    // Assert
    assert.throws(create, REQUIRED_PORTS_MESSAGE)
})

test("the controller requires a query port on the bridge", () => {
    // Arrange
    const ports = {
        onChange: () => {},
        publicText: copyModule.publicText,
        bridge: { command: bridgeRecorder().bridge.command },
    }

    // Act
    const create = () => shellModule.createShellController(ports)

    // Assert
    assert.throws(create, REQUIRED_PORTS_MESSAGE)
})

test("the controller requires a command port on the bridge", () => {
    // Arrange
    const ports = {
        onChange: () => {},
        publicText: copyModule.publicText,
        bridge: { query: bridgeRecorder().bridge.query },
    }

    // Act
    const create = () => shellModule.createShellController(ports)

    // Assert
    assert.throws(create, REQUIRED_PORTS_MESSAGE)
})

test("the controller starts idle and publishes nothing before an action", () => {
    // Arrange
    const recorder = bridgeRecorder()
    const snapshots: ShellState[] = []

    // Act
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: (state) => {
            snapshots.push(state)
        },
    })

    // Assert
    assert.deepEqual(controller.state(), shellModule.initialShellState())
    assert.deepEqual(snapshots, [])
    assert.deepEqual(recorder.calls, [])
})

test("refresh runs the command ensure before querying loop state and publishes loading then ready", async () => {
    // Arrange
    const recorder = bridgeRecorder()
    const snapshots: ShellState[] = []
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: (state) => {
            snapshots.push(state)
        },
    })

    // Act
    const state = await controller.refresh(" /repo ")

    // Assert
    assert.deepEqual(
        recorder.calls.map((call) => ({ port: call.port, method: call.method, args: call.args })),
        [
            { port: "command", method: "ensure", args: ["/repo"] },
            { port: "query", method: "loop", args: ["/repo"] },
        ],
    )
    assert.deepEqual(
        snapshots.map((snapshot) => snapshot.phase),
        ["loading", "ready"],
    )
    assert.equal(state.phase, "ready")
    assert.equal(state.directory, "/repo")
    assert.equal(state.initialized, true)
    assert.deepEqual(state.loop, { paused: false, ticks: 3 })
    assert.equal(state.error, "")
    assert.equal(state.notice, "")
    assert.equal(state.version, 2)
})

test("refresh records an uninitialized workspace result", async () => {
    // Arrange
    const recorder = bridgeRecorder({ ensure: async () => ({ initialized: false }) })
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "ready")
    assert.equal(state.initialized, false)
})

test("refresh reports a missing directory without calling the bridge", async () => {
    // Arrange
    const recorder = bridgeRecorder()
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.refresh(undefined)

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "no workspace folder is available")
    assert.deepEqual(recorder.calls, [])
})

test("refresh rejects a blank directory without calling the bridge", async () => {
    // Arrange
    const recorder = bridgeRecorder()
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.refresh("   ")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "no workspace folder is available")
    assert.deepEqual(recorder.calls, [])
})

test("refresh converts a non-Error query rejection into text", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        loop: async () => {
            throw "server offline"
        },
    })
    const snapshots: ShellState[] = []
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: (state) => {
            snapshots.push(state)
        },
    })

    // Act
    const state = await controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "server offline")
    assert.equal(state.busy, false)
    assert.ok(snapshots.every((snapshot) => snapshot.phase !== "ready"))
})

test("refresh fails before querying loop when the command ensure rejects", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        ensure: async () => {
            throw new Error("ensure failed")
        },
    })
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "ensure failed")
    assert.deepEqual(
        recorder.calls.map((call) => ({ port: call.port, method: call.method })),
        [{ port: "command", method: "ensure" }],
    )
})

// Boundary kind (R-0003): collaboration test through the owned bridge ports.
test("refresh surfaces an actionable timeout when the engine does not answer", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        ensure: async () => {
            throw new Error(
                'Fleet request "ensure" did not finish within 30 seconds, so the panel stopped waiting for it. ' +
                    "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart.",
            )
        },
    })
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.match(state.error, /^Fleet request "ensure" did not finish within 30 seconds/)
    assert.match(state.error, /Choose Retry/)
})

test("runTick parents the tick to the session and reports a canonical success notice", async () => {
    // Arrange
    const { controller, recorder } = await readyController()

    // Act
    const state = await controller.runTick("ses_parent")

    // Assert
    assert.deepEqual(recorder.calls, [
        { port: "command", method: "tick", args: ["/repo", { force: true, parent: "ses_parent" }] },
    ])
    assert.equal(state.notice, "tick started")
    assert.equal(state.noticeVariant, "success")
    assert.equal(state.busy, false)
    assert.equal(state.error, "")
})

test("the controller requires a publicText policy", () => {
    // Arrange
    const recorder = bridgeRecorder()
    const ports = { bridge: recorder.bridge, onChange: () => {} }

    // Act
    const create = () => shellModule.createShellController(ports)

    // Assert
    assert.throws(create, /requires bridge query\/command ports, an onChange callback, and a publicText policy/)
})

test("runTick omits the parent option when no parent session is given", async () => {
    // Arrange
    const recorder = bridgeRecorder({ tick: async () => ({ started: true, session: "ses_loop" }) })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.runTick()

    // Assert
    assert.deepEqual(recorder.calls, [{ port: "command", method: "tick", args: ["/repo", { force: true }] }])
    assert.equal(state.notice, "tick started")
    assert.equal(state.noticeVariant, "success")
})

test("runTick omits the parent option when the parent session is blank", async () => {
    // Arrange
    const recorder = bridgeRecorder({ tick: async () => ({ started: true, session: "ses_loop" }) })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.runTick("   ")

    // Assert
    assert.deepEqual(recorder.calls, [{ port: "command", method: "tick", args: ["/repo", { force: true }] }])
    assert.equal(state.notice, "tick started")
    assert.equal(state.noticeVariant, "success")
})

test("runTick reports the server reason as a warning when the tick cannot start", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        tick: async () => ({ started: false, reason: "a fleet tick is already running" }),
    })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.runTick()

    // Assert
    assert.equal(state.notice, "a fleet tick is already running")
    assert.equal(state.noticeVariant, "warning")
})

test("runTick falls back to a generic warning notice when no reason is returned", async () => {
    // Arrange
    const recorder = bridgeRecorder({ tick: async () => ({ started: false }) })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.runTick()

    // Assert
    assert.equal(state.notice, "tick was not started")
    assert.equal(state.noticeVariant, "warning")
})

test("runTick hides an internal tick reason behind the generic notice", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        tick: async () => ({ started: false, reason: "session ses_abc123 failed at /Users/dev/project" }),
    })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.runTick()

    // Assert
    assert.equal(state.notice, "tick was not started")
    assert.equal(state.noticeVariant, "warning")
})

test("refresh hides internal details from a displayed error", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        ensure: async () => {
            throw new Error("SQLite locked at /Users/dev/project/.fleet/board.sqlite3 ses_abc123")
        },
    })
    const controller = shellModule.createShellController(
        Object.assign({ bridge: recorder.bridge, onChange: () => {} }, { publicText: copyModule.publicText }),
    )

    // Act
    const state = await controller.refresh("/repo")

    // Assert
    assert.equal(state.phase, "error")
    assert.equal(state.error, "Check the Fleet log for details.")
})

test("runTick surfaces a command Error and restores the ready state", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        tick: async () => {
            throw new Error("command failed")
        },
    })
    const { controller, snapshots } = await readyController(recorder)

    // Act
    const state = await controller.runTick()

    // Assert
    assert.equal(state.phase, "ready")
    assert.equal(state.busy, false)
    assert.equal(state.error, "command failed")
    assert.equal(state.notice, "")
    assert.deepEqual(
        snapshots.map((snapshot) => snapshot.busy),
        [true, false],
    )
})

test("pauseFleet calls only the command pause port", async () => {
    // Arrange
    const { controller, recorder } = await readyController()

    // Act
    const state = await controller.pauseFleet()

    // Assert
    assert.deepEqual(recorder.calls, [{ port: "command", method: "pause", args: ["/repo"] }])
    assert.equal(state.notice, "fleet paused")
    assert.equal(state.error, "")
})

test("resumeFleet calls only the command resume port", async () => {
    // Arrange
    const { controller, recorder } = await readyController()

    // Act
    const state = await controller.resumeFleet()

    // Assert
    assert.deepEqual(recorder.calls, [{ port: "command", method: "resume", args: ["/repo"] }])
    assert.equal(state.notice, "fleet resumed")
    assert.equal(state.error, "")
})

test("an action before a workspace is loaded fails without touching either port", async () => {
    // Arrange
    const recorder = bridgeRecorder()
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        onChange: () => {},
        publicText: copyModule.publicText,
    })

    // Act
    const state = await controller.pauseFleet()

    // Assert
    assert.equal(state.error, "no workspace folder is available")
    assert.deepEqual(recorder.calls, [])
})

test("a second action while one is in flight is ignored without calling the bridge", async () => {
    // Arrange
    const pending = deferred<{ started: boolean; session?: string }>()
    const recorder = bridgeRecorder({ tick: () => pending.promise })
    const { controller } = await readyController(recorder)
    const inFlight = controller.runTick()
    const callsBefore = recorder.calls.length

    try {
        // Act
        const state = await controller.pauseFleet()

        // Assert
        assert.equal(state.busy, true)
        assert.equal(recorder.calls.length, callsBefore)
        assert.equal(
            recorder.calls.some((call) => call.method === "pause"),
            false,
        )
    } finally {
        pending.resolve({ started: true })
        await inFlight
    }
})

// Collaboration tests through the owned bridge and onChange ports: a routed
// refresh can overlap an in-flight action, so completion transitions must use
// the current snapshot rather than the snapshot captured before the await.
test("a routed refresh racing an in-flight tick keeps the latest directory and clears busy when the tick finishes first", async () => {
    // Arrange
    const tick = deferred<{ started: boolean; session?: string }>()
    const ensured = deferred<{ initialized: boolean }>()
    const loop = deferred<{ paused: boolean; ticks: number }>()
    let ensureCalls = 0
    let loopCalls = 0
    const recorder = bridgeRecorder({
        tick: () => tick.promise,
        ensure: async () => {
            ensureCalls += 1
            return ensureCalls === 1 ? { initialized: true } : await ensured.promise
        },
        loop: async () => {
            loopCalls += 1
            return loopCalls === 1 ? { paused: false, ticks: 3 } : await loop.promise
        },
    })
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: () => {},
    })
    await controller.refresh("/old")

    // Act
    const action = controller.runTick()
    const refresh = controller.refresh("/new")
    tick.resolve({ started: true, session: "ses_loop" })
    await action
    ensured.resolve({ initialized: true })
    loop.resolve({ paused: false, ticks: 3 })
    const state = await refresh

    // Assert
    assert.equal(state.phase, "ready")
    assert.equal(state.busy, false)
    assert.equal(state.directory, "/new")
    assert.equal(controller.state().directory, "/new")
    assert.equal(controller.state().busy, false)
})

test("a routed refresh racing an in-flight pause keeps the latest directory and clears busy when the refresh finishes first", async () => {
    // Arrange
    const pause = deferred<{ paused: boolean }>()
    const ensured = deferred<{ initialized: boolean }>()
    const loop = deferred<{ paused: boolean; ticks: number }>()
    let ensureCalls = 0
    let loopCalls = 0
    const recorder = bridgeRecorder({
        pause: () => pause.promise,
        ensure: async () => {
            ensureCalls += 1
            return ensureCalls === 1 ? { initialized: true } : await ensured.promise
        },
        loop: async () => {
            loopCalls += 1
            return loopCalls === 1 ? { paused: false, ticks: 3 } : await loop.promise
        },
    })
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: () => {},
    })
    await controller.refresh("/old")

    // Act
    const action = controller.pauseFleet()
    const refresh = controller.refresh("/new")
    ensured.resolve({ initialized: true })
    loop.resolve({ paused: false, ticks: 3 })
    await refresh
    const refreshState = controller.state()
    pause.resolve({ paused: true })
    const state = await action

    // Assert
    assert.equal(refreshState.phase, "ready")
    assert.equal(refreshState.busy, true)
    assert.equal(refreshState.directory, "/new")
    assert.equal(state.phase, "ready")
    assert.equal(state.busy, false)
    assert.equal(state.directory, "/new")
    assert.equal(controller.state().busy, false)
})

test("overlapping routed refreshes that complete out of order keep the newer initialized and loop state", async () => {
    // Arrange
    const oldEnsure = deferred<{ initialized: boolean }>()
    const oldLoop = deferred<{ paused: boolean; ticks: number }>()
    const newEnsure = deferred<{ initialized: boolean }>()
    const newLoop = deferred<{ paused: boolean; ticks: number }>()
    const recorder = bridgeRecorder({
        ensure: async (root) => (root === "/old" ? await oldEnsure.promise : await newEnsure.promise),
        loop: async (root) => (root === "/old" ? await oldLoop.promise : await newLoop.promise),
    })
    const snapshots: ShellState[] = []
    const controller = shellModule.createShellController({
        bridge: recorder.bridge,
        publicText: copyModule.publicText,
        onChange: (state) => {
            snapshots.push(state)
        },
    })

    // Act
    const oldRefresh = controller.refresh("/old")
    const newRefresh = controller.refresh("/new")
    newEnsure.resolve({ initialized: true })
    newLoop.resolve({ paused: false, ticks: 9 })
    const newState = await newRefresh
    oldEnsure.resolve({ initialized: false })
    oldLoop.resolve({ paused: true, ticks: 1 })
    const oldState = await oldRefresh
    const state = controller.state()

    // Assert
    assert.equal(newState.phase, "ready")
    assert.equal(newState.directory, "/new")
    assert.equal(newState.initialized, true)
    assert.deepEqual(newState.loop, { paused: false, ticks: 9 })
    assert.equal(oldState, newState)
    assert.equal(state.directory, "/new")
    assert.equal(state.phase, "ready")
    assert.equal(state.initialized, true)
    assert.deepEqual(state.loop, { paused: false, ticks: 9 })
    assert.equal(snapshots.filter((snapshot) => snapshot.phase === "ready").length, 1)
})

test("a stale refresh failure leaves the current directory and busy state intact", async () => {
    // Arrange
    const tick = deferred<{ started: boolean; session?: string }>()
    const oldEnsure = deferred<{ initialized: boolean }>()
    const newEnsure = deferred<{ initialized: boolean }>()
    const newLoop = deferred<{ paused: boolean; ticks: number }>()
    const recorder = bridgeRecorder({
        ensure: async (root) => {
            if (root === "/repo") return { initialized: true }
            return root === "/old" ? await oldEnsure.promise : await newEnsure.promise
        },
        loop: async (root) => {
            if (root === "/repo") return { paused: false, ticks: 3 }
            return await newLoop.promise
        },
        tick: () => tick.promise,
    })
    const snapshots: ShellState[] = []
    const controller = shellModule.createShellController(
        Object.assign(
            {
                bridge: recorder.bridge,
                onChange: (state: ShellState) => {
                    snapshots.push(state)
                },
            },
            { publicText: copyModule.publicText },
        ),
    )
    await controller.refresh("/repo")
    snapshots.length = 0

    // Act
    const action = controller.runTick()
    const oldRefresh = controller.refresh("/old")
    const newRefresh = controller.refresh("/new")
    newEnsure.resolve({ initialized: true })
    newLoop.resolve({ paused: false, ticks: 7 })
    await newRefresh
    oldEnsure.reject(new Error("stale failure"))
    const staleState = await oldRefresh
    const state = controller.state()
    tick.resolve({ started: true, session: "ses_loop" })
    const finalState = await action

    // Assert
    assert.equal(staleState, state)
    assert.equal(state.phase, "ready")
    assert.equal(state.error, "")
    assert.equal(state.busy, true)
    assert.equal(state.directory, "/new")
    assert.equal(state.initialized, true)
    assert.deepEqual(state.loop, { paused: false, ticks: 7 })
    assert.equal(
        snapshots.some((snapshot) => snapshot.phase === "error"),
        false,
    )
    assert.equal(finalState.busy, false)
    assert.equal(finalState.directory, "/new")
    assert.equal(finalState.error, "")
})

// Boundary kind (R-0003): contract guardrail for CQRS (R-0011). The pure-core
// panel shell and RPC bridge contain no direct store, board, filesystem, or
// network writes; every mutation goes through the injected command bridge.
test("guardrail: pure-core shell and bridge modules contain no direct board or store writes", () => {
    // Arrange
    const sources = [
        readFileSync(psychoscriptPath("shell.js"), "utf8"),
        readFileSync(psychoscriptPath("bridge.js"), "utf8"),
    ]
    const forbidden = /\brequire\s*\(|\bsqlite\b|board\.sqlite3|\bStore\b|\bwriteFile\b|\bfetch\s*\(|\bprocess\./i

    // Act
    const violations = sources.filter((source) => forbidden.test(source))

    // Assert
    assert.deepEqual(violations, [])
})

test("guardrail: the shell and bridge never route ensure through the query port", () => {
    // Arrange
    const sources = [
        readFileSync(psychoscriptPath("shell.js"), "utf8"),
        readFileSync(psychoscriptPath("bridge.js"), "utf8"),
    ]
    const forbidden = /\bquery\.ensure\b/

    // Act
    const violations = sources.filter((source) => forbidden.test(source))

    // Assert
    assert.deepEqual(violations, [])
})

test("resumeFleet reports the effective pause with its reason as a warning notice", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        resume: async () => ({ paused: true, paused_reason: " peak hours " }),
    })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.resumeFleet()

    // Assert
    assert.equal(state.notice, "Manual pause cleared. Auto ticks remain paused: peak hours")
    assert.equal(state.noticeVariant, "warning")
})

test("resumeFleet reports the effective pause without a reason as a warning notice", async () => {
    // Arrange
    const recorder = bridgeRecorder({ resume: async () => ({ paused: true }) })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.resumeFleet()

    // Assert
    assert.equal(state.notice, "Manual pause cleared. Auto ticks remain paused.")
    assert.equal(state.noticeVariant, "warning")
})

test("resumeFleet hides an internal pause reason while keeping the paused notice", async () => {
    // Arrange
    const recorder = bridgeRecorder({
        resume: async () => ({ paused: true, paused_reason: "session ses_abc123 at /Users/dev/project" }),
    })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.resumeFleet()

    // Assert
    assert.equal(state.notice, "Manual pause cleared. Auto ticks remain paused.")
})

test("a resume that returns nothing is treated as resumed", async () => {
    // Arrange
    const recorder = bridgeRecorder({ resume: async () => undefined })
    const { controller } = await readyController(recorder)

    // Act
    const state = await controller.resumeFleet()

    // Assert
    assert.equal(state.notice, "fleet resumed")
    assert.equal(state.noticeVariant, undefined)
})
