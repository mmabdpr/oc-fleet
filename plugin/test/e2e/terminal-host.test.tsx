import { describe, expect, it, vi } from "vitest"
import { launchTuiHost, resolveTerminalAdapters } from "./harness/terminal-host.ts"
import { permitUiExecutionGuard } from "./harness/ui-execution-guard.ts"
import {
    spawnNodePtyProcess,
    type TerminalExit,
    type TerminalKillMode,
    type TerminalProcess,
    type TerminalSpawnOptions,
} from "./harness/pty.ts"
import { createTerminalScreen, findTextInLines, type ScreenPoint, type TerminalScreen } from "./harness/screen.ts"
import { SYNC_ACK, SYNC_REQUEST } from "./harness/sync.ts"

// Collaboration tests for the harness composition root. The owned process and
// screen ports are exercised against the real PTY and terminal emulator in
// tui-interaction.test.tsx.

type FakeProcessOptions = {
    exitOnKill?: boolean | TerminalKillMode[]
    throwOnKill?: TerminalKillMode[]
    ackSync?: boolean
}

function createFakeProcess(options: FakeProcessOptions = {}) {
    const writes: string[] = []
    const killModes: TerminalKillMode[] = []
    const dataListeners = new Set<(data: string) => void>()
    const exitListeners = new Set<(event: TerminalExit) => void>()
    let disposed = false
    const exitOnKill = options.exitOnKill ?? true
    const process: TerminalProcess = {
        write(data) {
            writes.push(data)
            if (options.ackSync && data.includes(SYNC_REQUEST)) {
                for (const listener of [...dataListeners]) listener(SYNC_ACK)
            }
        },
        onData(listener) {
            dataListeners.add(listener)
            return () => dataListeners.delete(listener)
        },
        onExit(listener) {
            exitListeners.add(listener)
            return () => exitListeners.delete(listener)
        },
        kill(mode) {
            killModes.push(mode)
            if (options.throwOnKill?.includes(mode)) {
                throw new Error(`kill ${mode} failed`)
            }
            const shouldExit = exitOnKill === true || (Array.isArray(exitOnKill) && exitOnKill.includes(mode))
            if (shouldExit) {
                for (const listener of [...exitListeners]) listener({ exitCode: 0 })
            }
        },
        dispose() {
            disposed = true
        },
    }
    return {
        process,
        writes,
        killModes,
        emitData(data: string) {
            for (const listener of [...dataListeners]) listener(data)
        },
        emitExit(event: TerminalExit) {
            for (const listener of [...exitListeners]) listener(event)
        },
        isKilled: () => killModes.length > 0,
        isDisposed: () => disposed,
    }
}

function createFakeScreen(initialLines: string[] = []) {
    let lines = initialLines
    let responseWriter: ((data: string) => void) | undefined
    let disposed = false
    const feeds: string[] = []
    const screen: TerminalScreen = {
        feed(data) {
            feeds.push(data)
        },
        async flush() {},
        lines: () => lines,
        text: () => lines.join("\n"),
        find(needle, occurrence) {
            return findTextInLines(lines, needle, occurrence)
        },
        dispose() {
            disposed = true
        },
    }
    return {
        screen,
        setResponseWriter(writer: (data: string) => void) {
            responseWriter = writer
        },
        respond(data: string) {
            responseWriter?.(data)
        },
        setLines(next: string[]) {
            lines = next
        },
        feeds,
        isDisposed: () => disposed,
    }
}

async function launchWithFakes(
    options: {
        cols?: number
        rows?: number
        state?: "populated" | "empty" | "loading" | "error" | "blocked" | "tag-overflow"
        scenario?: "orchestrator-open" | "orchestrator-return"
        gracefulExitMs?: number
        forceKillMs?: number
        statePath?: string
        action?: string
    } = {},
    initialLines: string[] = [],
    processOptions: FakeProcessOptions = {},
) {
    const fakeProcess = createFakeProcess(processOptions)
    const fakeScreen = createFakeScreen(initialLines)
    let capturedSpawn: TerminalSpawnOptions | undefined
    let capturedSize: { cols: number; rows: number } | undefined
    const host = await launchTuiHost(options, {
        spawnProcess: async (spawnOptions) => {
            capturedSpawn = spawnOptions
            return fakeProcess.process
        },
        createScreen: (size, writeResponse) => {
            capturedSize = size
            fakeScreen.setResponseWriter(writeResponse)
            return fakeScreen.screen
        },
        uiExecutionGuard: permitUiExecutionGuard,
    })
    return {
        host,
        fakeProcess,
        fakeScreen,
        spawnOptions: () => capturedSpawn,
        screenSize: () => capturedSize,
    }
}

describe("terminal host orchestration (collaboration tests)", () => {
    it("uses the real PTY and screen adapters when none are injected", async () => {
        // Arrange
        const adapters = {}

        // Act
        const resolved = resolveTerminalAdapters(adapters)

        // Assert
        expect(resolved.spawnProcess).toBe(spawnNodePtyProcess)
        expect(resolved.createScreen).toBe(createTerminalScreen)
        expect(resolved.uiExecutionGuard).toBeDefined()
        expect(typeof resolved.uiExecutionGuard.assertAllowed).toBe("function")
        expect(resolved.uiExecutionGuard).not.toBe(permitUiExecutionGuard)
        expect(resolved.uiExecutionGuard.assertAllowed).not.toBe(permitUiExecutionGuard.assertAllowed)
    })

    it("launches the Bun fixture with terminal environment and viewport size", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()
        let spawnOptions: TerminalSpawnOptions | undefined
        let screenSize: { cols: number; rows: number } | undefined

        // Act
        const host = await launchTuiHost(
            { cols: 80, rows: 24 },
            {
                spawnProcess: async (options) => {
                    spawnOptions = options
                    return fakeProcess.process
                },
                createScreen: (size, writeResponse) => {
                    screenSize = size
                    fakeScreen.setResponseWriter(writeResponse)
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(spawnOptions).toBeDefined()
            expect(spawnOptions!.command).toMatch(/node_modules[\\/]bun[\\/]bin[\\/]bun\.exe$/)
            expect(spawnOptions!.args).toEqual([
                "--preload",
                "@opentui/solid/preload",
                expect.stringMatching(/test[\\/]e2e[\\/]fixtures[\\/]tui-host\.tsx$/),
            ])
            expect(spawnOptions!.env.TERM).toBe("xterm-256color")
            expect(spawnOptions!.env.TUI_HOST_COLS).toBe("80")
            expect(spawnOptions!.env.TUI_HOST_ROWS).toBe("24")
            expect(spawnOptions!.env.TUI_HOST_STATE).toBe("populated")
            expect(spawnOptions!.env.TUI_HOST_SCENARIO).toBeUndefined()
            expect(spawnOptions!.cols).toBe(80)
            expect(spawnOptions!.rows).toBe(24)
            expect(screenSize).toEqual({ cols: 80, rows: 24 })
        } finally {
            await host.dispose()
        }
    })

    it("passes the workflow fixture state path to the child environment", async () => {
        // Arrange
        const statePath = "/tmp/oc-fleet-tui-state.json"

        // Act
        const setup = await launchWithFakes({ statePath })

        // Assert
        try {
            expect(setup.spawnOptions()?.env.TUI_HOST_STATE_PATH).toBe(statePath)
        } finally {
            await setup.host.dispose()
        }
    })

    it("passes the requested terminal host action to the child environment", async () => {
        // Arrange
        const action = "glossary"

        // Act
        const setup = await launchWithFakes({ action })

        // Assert
        try {
            expect(setup.spawnOptions()?.env.TUI_HOST_ACTION).toBe("glossary")
        } finally {
            await setup.host.dispose()
        }
    })

    it("passes an initial plugin command and view to the terminal host", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()
        let spawnOptions: TerminalSpawnOptions | undefined

        // Act
        const host = await launchTuiHost(
            { command: "settings", view: "popup" },
            {
                spawnProcess: async (options) => {
                    spawnOptions = options
                    return fakeProcess.process
                },
                createScreen: (_size, writeResponse) => {
                    fakeScreen.setResponseWriter(writeResponse)
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(spawnOptions?.env.TUI_HOST_COMMAND).toBe("settings")
            expect(spawnOptions?.env.TUI_HOST_VIEW).toBe("popup")
        } finally {
            await host.dispose()
        }
    })

    it("passes the requested board fixture state to the terminal host", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()
        let spawnOptions: TerminalSpawnOptions | undefined

        // Act
        const host = await launchTuiHost(
            { state: "blocked" },
            {
                spawnProcess: async (options) => {
                    spawnOptions = options
                    return fakeProcess.process
                },
                createScreen: (_size, writeResponse) => {
                    fakeScreen.setResponseWriter(writeResponse)
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(spawnOptions?.env.TUI_HOST_STATE).toBe("blocked")
        } finally {
            await host.dispose()
        }
    })

    it("passes the tag overflow fixture state to the terminal host", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()
        let spawnOptions: TerminalSpawnOptions | undefined

        // Act
        const host = await launchTuiHost(
            { state: "tag-overflow" },
            {
                spawnProcess: async (options) => {
                    spawnOptions = options
                    return fakeProcess.process
                },
                createScreen: (_size, writeResponse) => {
                    fakeScreen.setResponseWriter(writeResponse)
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(spawnOptions?.env.TUI_HOST_STATE).toBe("tag-overflow")
        } finally {
            await host.dispose()
        }
    })

    it("passes the requested TUI orchestrator scenario to the child environment", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()
        let spawnOptions: TerminalSpawnOptions | undefined

        // Act
        const host = await launchTuiHost(
            { scenario: "orchestrator-open" },
            {
                spawnProcess: async (options) => {
                    spawnOptions = options
                    return fakeProcess.process
                },
                createScreen: (_size, writeResponse) => {
                    fakeScreen.setResponseWriter(writeResponse)
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(spawnOptions?.env.TUI_HOST_SCENARIO).toBe("orchestrator-open")
        } finally {
            await host.dispose()
        }
    })

    it("does not inherit an ambient TUI orchestrator scenario when none is requested", async () => {
        // Arrange
        vi.stubEnv("TUI_HOST_SCENARIO", "orchestrator-return")
        let setup: Awaited<ReturnType<typeof launchWithFakes>> | undefined
        try {
            // Act
            setup = await launchWithFakes()

            // Assert
            expect(setup.spawnOptions()?.env.TUI_HOST_SCENARIO).toBeUndefined()
        } finally {
            await setup?.host.dispose()
            vi.unstubAllEnvs()
        }
    })

    it("feeds process output into the terminal screen", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.fakeProcess.emitData("board output")

        // Assert
        expect(setup.fakeScreen.feeds).toEqual(["board output"])
    })

    it("strips a frame acknowledgment from screen output", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.fakeProcess.emitData(`before${SYNC_ACK}after`)

        // Assert
        expect(setup.fakeScreen.feeds).toEqual(["beforeafter"])
    })

    it("holds a partial frame acknowledgment until the next chunk", async () => {
        // Arrange
        const setup = await launchWithFakes()
        const split = SYNC_ACK.length - 5
        setup.fakeProcess.emitData(`before${SYNC_ACK.slice(0, split)}`)

        // Act
        setup.fakeProcess.emitData(`${SYNC_ACK.slice(split)}after`)

        // Assert
        expect(setup.fakeScreen.feeds).toEqual(["before", "after"])
    })

    it("does not feed an empty chunk after a frame acknowledgment", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.fakeProcess.emitData(SYNC_ACK)

        // Assert
        expect(setup.fakeScreen.feeds).toEqual([])
    })

    it("writes terminal query replies back to the process", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.fakeScreen.respond("terminal reply")

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["terminal reply"])
    })

    it("buffers a terminal query reply produced while the process is spawning", async () => {
        // Arrange
        const fakeProcess = createFakeProcess()
        const fakeScreen = createFakeScreen()

        // Act
        const host = await launchTuiHost(
            {},
            {
                spawnProcess: async () => fakeProcess.process,
                createScreen: (_size, writeResponse) => {
                    writeResponse("early reply")
                    return fakeScreen.screen
                },
                uiExecutionGuard: permitUiExecutionGuard,
            },
        )

        // Assert
        try {
            expect(fakeProcess.writes).toEqual(["early reply"])
        } finally {
            await host.dispose()
        }
    })

    it("writes raw terminal input to the process", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.host.write("v")

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["v"])
    })

    it("writes a mouse press at the screen cell", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.host.press({ column: 7, row: 3 })

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["\x1b[<0;7;3M"])
    })

    it("writes a mouse release at the screen cell", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.host.release({ column: 7, row: 3 })

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["\x1b[<0;7;3m"])
    })

    it("writes a click as a press and release at the screen cell", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.host.click({ column: 5, row: 2 })

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["\x1b[<0;5;2M\x1b[<0;5;2m"])
    })

    it("writes a named key as a terminal escape sequence", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        setup.host.key("down")

        // Assert
        expect(setup.fakeProcess.writes).toEqual(["\x1b[B"])
    })

    it("finds text on the current screen", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board", "Ready"])

        // Act
        const point = setup.host.findText("Ready")

        // Assert
        expect(point).toEqual({ column: 1, row: 2 })
    })

    it("returns the rendered screen text", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board", "Ready"])

        // Act
        const text = setup.host.text()

        // Assert
        expect(text).toBe("Fleet board\nReady")
    })

    it("waits for text and returns its screen cell", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board", "Ready"])

        // Act
        const point: ScreenPoint = await setup.host.waitForText("Ready")

        // Assert
        expect(point).toEqual({ column: 1, row: 2 })
    })

    it("times out while waiting for text that never appears", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board"])

        // Act
        const waiting = setup.host.waitForText("Ready", 0, 10)

        // Assert
        await expect(waiting).rejects.toThrow(/Timed out waiting for "Ready"/)
    })

    it("times out while waiting for text that never disappears", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board"])

        // Act
        const waiting = setup.host.waitForTextGone("Fleet board", 10)

        // Assert
        await expect(waiting).rejects.toThrow(/Timed out waiting for "Fleet board" to disappear/)
    })

    it("returns when the awaited text disappears", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board"])
        setup.fakeScreen.setLines([])

        // Act
        const waiting = setup.host.waitForTextGone("Fleet board", 100)

        // Assert
        await expect(waiting).resolves.toBeUndefined()
    })

    it("reports an exited process while waiting for text", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board"])
        setup.fakeProcess.emitExit({ exitCode: 2 })

        // Act
        const waiting = setup.host.waitForText("Ready", 0, 100)

        // Assert
        await expect(waiting).rejects.toThrow(/exited with code 2/)
    })

    it("reports an exited process while waiting for text to disappear", async () => {
        // Arrange
        const setup = await launchWithFakes({}, ["Fleet board"])
        setup.fakeProcess.emitExit({ exitCode: 3 })

        // Act
        const waiting = setup.host.waitForTextGone("Fleet board", 100)

        // Assert
        await expect(waiting).rejects.toThrow(/exited with code 3/)
    })

    it("waits for a rendered frame acknowledgment after a sync request", async () => {
        // Arrange
        const setup = await launchWithFakes({}, [], { ackSync: true })

        // Act
        await setup.host.sync(100)

        // Assert
        expect(setup.fakeProcess.writes).toEqual([SYNC_REQUEST])
    })

    it("times out while waiting for a frame acknowledgment", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        const syncing = setup.host.sync(10)

        // Assert
        await expect(syncing).rejects.toThrow(/Timed out waiting for a TUI frame sync/)
    })

    it("reports an exited process while waiting for a frame acknowledgment", async () => {
        // Arrange
        const setup = await launchWithFakes()
        setup.fakeProcess.emitExit({ exitCode: 4 })

        // Act
        const syncing = setup.host.sync(100)

        // Assert
        await expect(syncing).rejects.toThrow(/exited with code 4/)
    })

    it("waits for a requested duration", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        const waiting = setup.host.wait(1)

        // Assert
        await expect(waiting).resolves.toBeUndefined()
    })

    it("kills the process and disposes the screen on shutdown", async () => {
        // Arrange
        const setup = await launchWithFakes()

        // Act
        await setup.host.dispose()

        // Assert
        expect(setup.fakeProcess.killModes).toEqual(["graceful"])
        expect(setup.fakeProcess.isDisposed()).toBe(true)
        expect(setup.fakeScreen.isDisposed()).toBe(true)
    })

    it("does not repeat shutdown when dispose is called again", async () => {
        // Arrange
        const setup = await launchWithFakes()
        await setup.host.dispose()

        // Act
        await setup.host.dispose()

        // Assert
        expect(setup.fakeProcess.killModes).toEqual(["graceful"])
        expect(setup.fakeProcess.isDisposed()).toBe(true)
        expect(setup.fakeScreen.isDisposed()).toBe(true)
    })

    it("skips cleanup signals and disposes the screen when the process already exited", async () => {
        // Arrange
        const setup = await launchWithFakes()
        setup.fakeProcess.emitExit({ exitCode: 0 })

        // Act
        await setup.host.dispose()

        // Assert
        expect(setup.fakeProcess.killModes).toEqual([])
        expect(setup.fakeScreen.isDisposed()).toBe(true)
    })

    it("escalates to a forced kill when graceful shutdown does not exit", async () => {
        // Arrange
        const setup = await launchWithFakes({ gracefulExitMs: 5, forceKillMs: 50 }, [], {
            exitOnKill: ["force"],
        })

        // Act
        await setup.host.dispose()

        // Assert
        expect(setup.fakeProcess.killModes).toEqual(["graceful", "force"])
        expect(setup.fakeScreen.isDisposed()).toBe(true)
    })

    it("disposes the screen when the process fails to launch", async () => {
        // Arrange
        const fakeScreen = createFakeScreen()
        const adapters = {
            spawnProcess: async () => {
                throw new Error("spawn failed")
            },
            createScreen: () => fakeScreen.screen,
            uiExecutionGuard: permitUiExecutionGuard,
        }

        // Act
        const launching = launchTuiHost({}, adapters)

        // Assert
        await expect(launching).rejects.toThrow("spawn failed")
        expect(fakeScreen.isDisposed()).toBe(true)
    })

    it("fails shutdown when the process cannot be confirmed exited", async () => {
        // Arrange
        const setup = await launchWithFakes({ gracefulExitMs: 5, forceKillMs: 5 }, ["captured screen"], {
            exitOnKill: [],
            throwOnKill: ["graceful", "force"],
        })

        // Act
        const disposing = setup.host.dispose()

        // Assert
        await expect(disposing).rejects.toThrow(/did not exit after forced kill[\s\S]*captured screen/)
        expect(setup.fakeProcess.killModes).toEqual(["graceful", "force"])
        expect(setup.fakeProcess.isDisposed()).toBe(true)
        expect(setup.fakeScreen.isDisposed()).toBe(true)
    })
})
