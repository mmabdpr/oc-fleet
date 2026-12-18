import { afterEach, describe, expect, it } from "vitest"
import { existsSync } from "node:fs"
import { dirname } from "node:path"
import {
    createSpawnTerminalProcess,
    createTerminalProcess,
    spawnNodePtyProcess,
    type NodePtyChild,
    type NodePtySpawnOptions,
    type TerminalExit,
    type TerminalKillMode,
    type TerminalProcess,
    type TerminalSpawnOptions,
    type TerminalTermination,
} from "./harness/pty.ts"
import { SUPERVISOR_CONFIG_ENV, parseSupervisorConfig, type SupervisorChannel } from "./harness/pty-supervisor.ts"
import { createTerminalScreen, type TerminalScreen } from "./harness/screen.ts"

// Thin contract, collaboration, and true external-boundary integration tests
// for the owned terminal ports. The terminal-host orchestration tests replace
// these ports with fakes; the tests below exercise the owned adapter wrappers
// and the real @xterm/headless and @lydell/node-pty adapters.

const ECHO_SCRIPT = [
    'process.stdout.write("ready\\n")',
    'process.stdin.on("data", (chunk) => {',
    "const line = chunk.toString().trim()",
    'process.stdout.write("echo:" + line + "\\n")',
    "})",
].join("; ")

const GRACEFUL_EXIT_SCRIPT = [
    'process.on("SIGTERM", () => process.exit(42))',
    "setInterval(() => {}, 1000)",
    'process.stdout.write("ready\\n")',
].join("; ")

const IGNORE_SIGTERM_SCRIPT = [
    'process.on("SIGTERM", () => {})',
    "setInterval(() => {}, 1000)",
    'process.stdout.write("ready\\n")',
].join("; ")

const WAIT_TIMEOUT_MS = 5000
const POLL_INTERVAL_MS = 10

function delay(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms))
}

type EchoChild = {
    process: TerminalProcess
    output(): string
    exit: Promise<TerminalExit>
    stopData(): void
    stopExit(): void
}

const cleanups: (() => Promise<void> | void)[] = []

afterEach(async () => {
    while (cleanups.length > 0) await cleanups.pop()!()
})

function spawnChild(script: string): EchoChild {
    const child = spawnNodePtyProcess({
        command: process.execPath,
        args: ["-e", script],
        cwd: process.cwd(),
        env: { ...process.env, TERM: "xterm-256color" },
        cols: 80,
        rows: 24,
    })
    let output = ""
    let exited = false
    let resolveExit!: (event: TerminalExit) => void
    const exit = new Promise<TerminalExit>((resolve) => {
        resolveExit = resolve
    })
    const stopData = child.onData((data) => {
        output += data
    })
    const stopExit = child.onExit((event) => {
        exited = true
        resolveExit(event)
    })
    cleanups.push(async () => {
        stopData()
        if (!exited) {
            try {
                child.kill("force")
            } catch {
                // The child already exited.
            }
            try {
                await confirmExit(exit)
            } catch {
                // Shutdown still releases the adapter resources below.
            }
        }
        stopExit()
        child.dispose()
    })
    return {
        process: child,
        output: () => output,
        exit,
        stopData,
        stopExit,
    }
}

async function waitForOutput(child: EchoChild, needle: string): Promise<void> {
    const deadline = Date.now() + WAIT_TIMEOUT_MS
    while (!child.output().includes(needle)) {
        if (Date.now() >= deadline) {
            throw new Error(`timed out waiting for "${needle}" in PTY output: ${JSON.stringify(child.output())}`)
        }
        await delay(POLL_INTERVAL_MS)
    }
}

async function confirmExit(exit: Promise<TerminalExit>): Promise<TerminalExit> {
    const deadline = Date.now() + WAIT_TIMEOUT_MS
    for (;;) {
        const result = await Promise.race([exit, delay(POLL_INTERVAL_MS).then(() => undefined)])
        if (result) return result
        if (Date.now() >= deadline) throw new Error("timed out waiting for the PTY process to exit")
    }
}

describe("terminal screen adapter (contract tests)", () => {
    const screens: TerminalScreen[] = []

    function createScreen(onResponse: (data: string) => void = () => {}): TerminalScreen {
        const screen = createTerminalScreen({ cols: 20, rows: 5 }, onResponse)
        screens.push(screen)
        return screen
    }

    afterEach(() => {
        while (screens.length > 0) screens.pop()?.dispose()
    })

    it("renders fed output and locates text with one-based coordinates", async () => {
        // Arrange
        const screen = createScreen()

        // Act
        screen.feed("alpha\r\nbeta")

        // Assert
        await screen.flush()
        expect(screen.lines().slice(0, 2)).toEqual(["alpha", "beta"])
        expect(screen.text()).toContain("beta")
        expect(screen.find("beta")).toEqual({ column: 1, row: 2 })
    })

    it("replies to a terminal capability query through the response writer", async () => {
        // Arrange
        const responses: string[] = []
        const screen = createScreen((data) => responses.push(data))

        // Act
        screen.feed("\x1b[c")

        // Assert
        await screen.flush()
        expect(responses).toEqual(["\x1b[?1;2c"])
    })

    it("maps a match after a wide glyph to its terminal cell column", async () => {
        // Arrange
        const screen = createScreen()

        // Act
        screen.feed("界Changed")

        // Assert
        await screen.flush()
        expect(screen.find("Changed")).toEqual({ column: 3, row: 1 })
    })

    it("keeps blank cells in a cursor-created gap as spaces", async () => {
        // Arrange
        const screen = createScreen()

        // Act
        screen.feed("ab\x1b[1;5Hcd")

        // Assert
        await screen.flush()
        expect(screen.find("ab  cd")).toEqual({ column: 1, row: 1 })
        expect(screen.find("abcd")).toBeUndefined()
    })
})

function createFakePtyChild() {
    const writes: string[] = []
    const kills: (string | undefined)[] = []
    const dataListeners = new Set<(data: string) => void>()
    const exitListeners = new Set<(event: TerminalExit) => void>()
    let exitSubscriptionDisposed = false
    const child: NodePtyChild = {
        write(data) {
            writes.push(data)
        },
        onData(listener) {
            dataListeners.add(listener)
            return { dispose: () => dataListeners.delete(listener) }
        },
        onExit(listener) {
            exitListeners.add(listener)
            return {
                dispose: () => {
                    exitSubscriptionDisposed = true
                    exitListeners.delete(listener)
                },
            }
        },
        kill(signal) {
            kills.push(signal)
        },
    }
    return {
        child,
        writes,
        kills,
        isExitSubscriptionDisposed: () => exitSubscriptionDisposed,
        emitData(data: string) {
            for (const listener of [...dataListeners]) listener(data)
        },
        emitExit(event: TerminalExit) {
            for (const listener of [...exitListeners]) listener(event)
        },
    }
}

function createFakeTermination(onTerminate?: (mode: TerminalKillMode) => void) {
    const modes: TerminalKillMode[] = []
    let disposeCount = 0
    const termination: TerminalTermination = {
        terminate(mode) {
            modes.push(mode)
            onTerminate?.(mode)
        },
        dispose() {
            disposeCount += 1
        },
    }
    return {
        termination,
        modes,
        disposeCount: () => disposeCount,
    }
}

function createFakeSpawner() {
    const calls: { command: string; args: readonly string[]; options: NodePtySpawnOptions }[] = []
    const fake = createFakePtyChild()
    return {
        spawnPty(command: string, args: readonly string[], options: NodePtySpawnOptions): NodePtyChild {
            calls.push({ command, args, options })
            return fake.child
        },
        calls,
        fake,
    }
}

function createFakeChannel() {
    const socketPaths: string[] = []
    const modes: TerminalKillMode[] = []
    let disposeCount = 0
    return {
        createChannel(socketPath: string): SupervisorChannel {
            socketPaths.push(socketPath)
            return {
                terminate(mode) {
                    modes.push(mode)
                },
                dispose() {
                    disposeCount += 1
                },
            }
        },
        socketPaths,
        modes,
        disposeCount: () => disposeCount,
    }
}

const BASE_SPAWN_OPTIONS: TerminalSpawnOptions = {
    command: "target-command",
    args: ["echo", "hi"],
    cwd: "workspace",
    env: { TERM: "xterm-256color" },
    cols: 100,
    rows: 30,
}

describe("PTY process wrapper (collaboration tests)", () => {
    it("forwards writes to the PTY child", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, createFakeTermination().termination)

        // Act
        child.write("ping\r")

        // Assert
        expect(fake.writes).toEqual(["ping\r"])
    })

    it("delivers PTY output to subscribed listeners", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, createFakeTermination().termination)
        const received: string[] = []
        child.onData((data) => received.push(data))

        // Act
        fake.emitData("echo:ping")

        // Assert
        expect(received).toEqual(["echo:ping"])
    })

    it("stops delivering PTY output after unsubscribing", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, createFakeTermination().termination)
        const received: string[] = []
        const stop = child.onData((data) => received.push(data))
        stop()

        // Act
        fake.emitData("echo:late")

        // Assert
        expect(received).toEqual([])
    })

    it("delivers PTY exit events to subscribed listeners", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, createFakeTermination().termination)
        const received: TerminalExit[] = []
        child.onExit((event) => received.push(event))

        // Act
        fake.emitExit({ exitCode: 7, signal: 15 })

        // Assert
        expect(received).toEqual([{ exitCode: 7, signal: 15 }])
    })

    it("stops delivering PTY exit events after unsubscribing", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, createFakeTermination().termination)
        const received: TerminalExit[] = []
        const stop = child.onExit((event) => received.push(event))
        stop()

        // Act
        fake.emitExit({ exitCode: 7 })

        // Assert
        expect(received).toEqual([])
    })

    it.each(["graceful", "force"] as const)(
        "forwards a %s termination request to the stable termination port",
        (mode) => {
            // Arrange
            const fake = createFakePtyChild()
            const termination = createFakeTermination()
            const child = createTerminalProcess(fake.child, termination.termination)

            // Act
            child.kill(mode)

            // Assert
            expect(termination.modes).toEqual([mode])
            expect(fake.kills).toEqual([])
        },
    )

    it("does not forward a cleanup kill after the child has exited", () => {
        // Arrange
        const fake = createFakePtyChild()
        const termination = createFakeTermination()
        const child = createTerminalProcess(fake.child, termination.termination)
        fake.emitExit({ exitCode: 42 })

        // Act
        child.kill("force")

        // Assert
        expect(termination.modes).toEqual([])
        expect(fake.kills).toEqual([])
    })

    it("delivers a kill request once when the process exits during termination", () => {
        // Arrange
        const fake = createFakePtyChild()
        const termination = createFakeTermination(() => {
            fake.emitExit({ exitCode: 0 })
        })
        const child = createTerminalProcess(fake.child, termination.termination)

        // Act
        child.kill("force")

        // Assert
        expect(termination.modes).toEqual(["force"])
        expect(fake.kills).toEqual([])
    })

    it("disposes the child exit subscription and the termination port", () => {
        // Arrange
        const fake = createFakePtyChild()
        const termination = createFakeTermination()
        const child = createTerminalProcess(fake.child, termination.termination)

        // Act
        child.dispose()

        // Assert
        expect(fake.isExitSubscriptionDisposed()).toBe(true)
        expect(termination.disposeCount()).toBe(1)
    })
})

describe("PTY process spawner platform selection (collaboration tests)", () => {
    it("launches the original command with bundled ConPTY on Windows", () => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "win32",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })

        // Act
        const child = spawnProcess(BASE_SPAWN_OPTIONS)
        cleanups.push(() => child.dispose())

        // Assert
        expect(spawner.calls).toEqual([
            {
                command: "target-command",
                args: ["echo", "hi"],
                options: {
                    name: "xterm-256color",
                    cols: 100,
                    rows: 30,
                    cwd: "workspace",
                    env: { TERM: "xterm-256color" },
                    useConptyDll: true,
                },
            },
        ])
        expect(channels.socketPaths).toEqual([])
    })

    it("terminates a Windows PTY child without a signal argument", () => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "win32",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })
        const child = spawnProcess(BASE_SPAWN_OPTIONS)
        cleanups.push(() => child.dispose())

        // Act
        child.kill("graceful")

        // Assert
        expect(spawner.fake.kills).toEqual([undefined])
    })

    it("disposes a Windows PTY child without signaling it", () => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "win32",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })
        const child = spawnProcess(BASE_SPAWN_OPTIONS)

        // Act
        child.dispose()

        // Assert
        expect(spawner.fake.isExitSubscriptionDisposed()).toBe(true)
        expect(spawner.fake.kills).toEqual([])
    })

    it("launches a supervisor process with the target configuration on POSIX", () => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "linux",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })

        // Act
        const child = spawnProcess(BASE_SPAWN_OPTIONS)
        cleanups.push(() => child.dispose())

        // Assert
        expect(spawner.calls).toHaveLength(1)
        const call = spawner.calls[0]
        expect(call.command).toBe(process.execPath)
        expect(call.args.slice(0, 2)).toEqual(["--input-type=module", "-e"])
        expect(call.args[2]).toContain("pty-supervisor.ts")
        expect(call.args[2]).toContain("runSupervisorFromEnv")
        expect(call.options.useConptyDll).toBeUndefined()
        expect(call.options.name).toBe("xterm-256color")
        expect(call.options.cols).toBe(100)
        expect(call.options.rows).toBe(30)
        expect(call.options.cwd).toBe("workspace")
        expect(call.options.env.TERM).toBe("xterm-256color")
        const config = parseSupervisorConfig(call.options.env[SUPERVISOR_CONFIG_ENV])
        expect(config).toEqual({
            command: BASE_SPAWN_OPTIONS.command,
            args: BASE_SPAWN_OPTIONS.args,
            cwd: BASE_SPAWN_OPTIONS.cwd,
            socketPath: channels.socketPaths[0],
        })
        expect(config.socketPath.endsWith("control.sock")).toBe(true)
    })

    it.each(["graceful", "force"] as const)("forwards a %s termination request to the supervisor channel", (mode) => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "darwin",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })
        const child = spawnProcess(BASE_SPAWN_OPTIONS)
        cleanups.push(() => child.dispose())

        // Act
        child.kill(mode)

        // Assert
        expect(channels.modes).toEqual([mode])
        expect(spawner.fake.kills).toEqual([])
    })

    it("disposes the supervisor channel and removes its control directory", () => {
        // Arrange
        const spawner = createFakeSpawner()
        const channels = createFakeChannel()
        const spawnProcess = createSpawnTerminalProcess({
            platform: "linux",
            spawnPty: spawner.spawnPty,
            createChannel: channels.createChannel,
        })
        const child = spawnProcess(BASE_SPAWN_OPTIONS)
        const directory = dirname(channels.socketPaths[0])

        // Act
        child.dispose()

        // Assert
        expect(channels.disposeCount()).toBe(1)
        expect(existsSync(directory)).toBe(false)
        expect(spawner.fake.isExitSubscriptionDisposed()).toBe(true)
    })
})

describe("PTY process adapter (true external-boundary integration tests)", () => {
    it("writes input and delivers process output through a real PTY", async () => {
        // Arrange
        const child = spawnChild(ECHO_SCRIPT)
        await waitForOutput(child, "ready")

        // Act
        child.process.write("ping\r")

        // Assert
        await waitForOutput(child, "echo:ping")
        expect(child.output()).toContain("echo:ping")
    })

    it("terminates a SIGTERM-handling process with a graceful kill request", async () => {
        // Arrange
        const child = spawnChild(GRACEFUL_EXIT_SCRIPT)
        await waitForOutput(child, "ready")

        // Act
        child.process.kill("graceful")

        // Assert
        const event = await confirmExit(child.exit)
        if (process.platform === "win32") {
            expect(typeof event.exitCode).toBe("number")
        } else {
            expect(event.exitCode).toBe(42)
        }
    })

    it("terminates a SIGTERM-ignoring process with a forced kill request", async () => {
        // Arrange
        const child = spawnChild(IGNORE_SIGTERM_SCRIPT)
        await waitForOutput(child, "ready")

        // Act
        child.process.kill("force")

        // Assert
        const event = await confirmExit(child.exit)
        if (process.platform === "win32") {
            expect(typeof event.exitCode).toBe("number")
        } else {
            expect(event.signal).toBe(9)
        }
    })
})
