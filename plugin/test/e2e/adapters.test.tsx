import { afterEach, describe, expect, it } from "vitest"
import {
    createTerminalProcess,
    spawnNodePtyProcess,
    type NodePtyChild,
    type TerminalExit,
    type TerminalProcess,
} from "./harness/pty.ts"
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
        stopExit()
        if (exited) return
        try {
            child.kill("force")
        } catch {
            // The child already exited.
        }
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
        pid: 4242,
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

function createFakeIdentity(initial: string | undefined) {
    let current = initial
    const reads: number[] = []
    return {
        read(pid: number) {
            reads.push(pid)
            return current
        },
        set(next: string | undefined) {
            current = next
        },
        reads,
    }
}

describe("PTY process wrapper (collaboration tests)", () => {
    const identity = () => createFakeIdentity("4242:Thu Dec 17 21:00:00 2026")

    it("forwards writes to the PTY child", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, "linux", identity().read)

        // Act
        child.write("ping\r")

        // Assert
        expect(fake.writes).toEqual(["ping\r"])
    })

    it("delivers PTY output to subscribed listeners", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, "linux", identity().read)
        const received: string[] = []
        child.onData((data) => received.push(data))

        // Act
        fake.emitData("echo:ping")

        // Assert
        expect(received).toEqual(["echo:ping"])
    })

    it("delivers PTY exit events to subscribed listeners", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, "linux", identity().read)
        const received: TerminalExit[] = []
        child.onExit((event) => received.push(event))

        // Act
        fake.emitExit({ exitCode: 7, signal: 15 })

        // Assert
        expect(received).toEqual([{ exitCode: 7, signal: 15 }])
    })

    it("forwards a kill request with the mapped POSIX signal while running", () => {
        // Arrange
        const fake = createFakePtyChild()
        const processIdentity = identity()
        const child = createTerminalProcess(fake.child, "linux", processIdentity.read)

        // Act
        child.kill("force")

        // Assert
        expect(fake.kills).toEqual(["SIGKILL"])
        expect(processIdentity.reads).toEqual([4242, 4242])
    })

    it("forwards a signal-free kill on Windows without reading POSIX identity", () => {
        // Arrange
        const fake = createFakePtyChild()
        const processIdentity = identity()
        const child = createTerminalProcess(fake.child, "win32", processIdentity.read)

        // Act
        child.kill("graceful")

        // Assert
        expect(fake.kills).toEqual([undefined])
        expect(processIdentity.reads).toEqual([])
    })

    it("does not forward a cleanup kill after the child has exited", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, "linux", identity().read)
        fake.emitExit({ exitCode: 42 })

        // Act
        child.kill("force")

        // Assert
        expect(fake.kills).toEqual([])
    })

    it.each(["graceful", "force"] as const)(
        "does not signal a reused PID after native exit before the exit callback (%s)",
        (mode) => {
            // Arrange
            const fake = createFakePtyChild()
            const processIdentity = identity()
            const child = createTerminalProcess(fake.child, "linux", processIdentity.read)
            processIdentity.set("4242:Thu Dec 17 21:00:01 2026")

            // Act
            child.kill(mode)

            // Assert
            expect(fake.kills).toEqual([])
        },
    )

    it("does not signal when the spawned process is gone before the exit callback", () => {
        // Arrange
        const fake = createFakePtyChild()
        const processIdentity = identity()
        const child = createTerminalProcess(fake.child, "linux", processIdentity.read)
        processIdentity.set(undefined)

        // Act
        child.kill("force")

        // Assert
        expect(fake.kills).toEqual([])
    })

    it("does not signal when the process identity could not be captured at spawn", () => {
        // Arrange
        const fake = createFakePtyChild()
        const processIdentity = createFakeIdentity(undefined)
        const child = createTerminalProcess(fake.child, "linux", processIdentity.read)
        processIdentity.set("4242:Thu Dec 17 21:00:01 2026")

        // Act
        child.kill("force")

        // Assert
        expect(fake.kills).toEqual([])
    })

    it("disposes the underlying child exit subscription", () => {
        // Arrange
        const fake = createFakePtyChild()
        const child = createTerminalProcess(fake.child, "linux", identity().read)

        // Act
        child.dispose()

        // Assert
        expect(fake.isExitSubscriptionDisposed()).toBe(true)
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
