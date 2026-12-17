import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence, type NamedKey } from "./input.ts"
import { spawnNodePtyProcess, type SpawnTerminalProcess, type TerminalExit, type TerminalProcess } from "./pty.ts"
import { createTerminalScreen, type ScreenPoint, type TerminalScreen } from "./screen.ts"

export type TuiTerminalHost = {
    screen: TerminalScreen
    write(data: string): void
    press(point: ScreenPoint): void
    release(point: ScreenPoint): void
    click(point: ScreenPoint): void
    key(key: NamedKey): void
    findText(needle: string, occurrence?: number): ScreenPoint | undefined
    waitForText(needle: string, occurrence?: number, timeoutMs?: number): Promise<ScreenPoint>
    waitForTextGone(needle: string, timeoutMs?: number): Promise<void>
    wait(ms: number): Promise<void>
    text(): string
    exit: Promise<TerminalExit>
    dispose(): Promise<void>
}

export type TuiTerminalHostOptions = {
    cols?: number
    rows?: number
    timeoutMs?: number
    platform?: NodeJS.Platform
}

export type TuiTerminalHostAdapters = {
    spawnProcess?: SpawnTerminalProcess
    createScreen?: (size: { cols: number; rows: number }, writeResponse: (data: string) => void) => TerminalScreen
}

const DEFAULT_COLS = 150
const DEFAULT_ROWS = 45
const DEFAULT_TIMEOUT_MS = 5000
const POLL_INTERVAL_MS = 20

function pluginRoot(): string {
    return resolve(dirname(fileURLToPath(import.meta.url)), "../../..")
}

function childEnvironment(cols: number, rows: number): Record<string, string | undefined> {
    return {
        ...process.env,
        TERM: "xterm-256color",
        COLORTERM: "truecolor",
        TUI_HOST_COLS: String(cols),
        TUI_HOST_ROWS: String(rows),
    }
}

function delay(ms: number): Promise<void> {
    return new Promise((resolveDelay) => setTimeout(resolveDelay, ms))
}

/**
 * Composition root for the terminal interaction harness: launches the real
 * TUI host fixture under a pseudoterminal, feeds its output through a headless
 * terminal emulator, and sends terminal input bytes back to the process.
 */
export function launchTuiHost(
    options: TuiTerminalHostOptions = {},
    adapters: TuiTerminalHostAdapters = {},
): TuiTerminalHost {
    const cols = options.cols ?? DEFAULT_COLS
    const rows = options.rows ?? DEFAULT_ROWS
    const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS
    const spawnProcess = adapters.spawnProcess ?? spawnNodePtyProcess
    const createScreen = adapters.createScreen ?? createTerminalScreen
    const root = pluginRoot()
    const platform = options.platform ?? process.platform
    const bunBinary = resolve(root, "node_modules", ".bin", platform === "win32" ? "bun.cmd" : "bun")
    const fixture = resolve(root, "test", "e2e", "fixtures", "tui-host.tsx")

    const processRef: { current?: TerminalProcess } = {}
    const screen = createScreen({ cols, rows }, (data) => processRef.current?.write(data))
    const activeProcess = spawnProcess({
        command: bunBinary,
        args: ["--preload", "@opentui/solid/preload", fixture],
        cwd: root,
        env: childEnvironment(cols, rows),
        cols,
        rows,
    })
    processRef.current = activeProcess

    let exited: TerminalExit | undefined
    let resolveExit!: (event: TerminalExit) => void
    const exit = new Promise<TerminalExit>((resolveExitPromise) => {
        resolveExit = resolveExitPromise
    })
    const dataSubscription = activeProcess.onData((data) => screen.feed(data))
    const exitSubscription = activeProcess.onExit((event) => {
        exited = event
        resolveExit(event)
    })

    const flushAndFind = async (needle: string, occurrence: number): Promise<ScreenPoint | undefined> => {
        await screen.flush()
        return screen.find(needle, occurrence)
    }

    const waitForText = async (needle: string, occurrence = 0, waitTimeoutMs = timeoutMs): Promise<ScreenPoint> => {
        const deadline = Date.now() + waitTimeoutMs
        for (;;) {
            const point = await flushAndFind(needle, occurrence)
            if (point) return point
            if (exited) {
                throw new Error(
                    `TUI host exited with code ${exited.exitCode} while waiting for "${needle}".\n${screen.text()}`,
                )
            }
            if (Date.now() >= deadline) {
                throw new Error(`Timed out waiting for "${needle}" in the TUI host.\n${screen.text()}`)
            }
            await delay(POLL_INTERVAL_MS)
        }
    }

    const waitForTextGone = async (needle: string, waitTimeoutMs = timeoutMs): Promise<void> => {
        const deadline = Date.now() + waitTimeoutMs
        for (;;) {
            if (!(await flushAndFind(needle, 0))) return
            if (Date.now() >= deadline) {
                throw new Error(`Timed out waiting for "${needle}" to disappear.\n${screen.text()}`)
            }
            await delay(POLL_INTERVAL_MS)
        }
    }

    return {
        screen,
        write(data) {
            activeProcess.write(data)
        },
        press(point) {
            activeProcess.write(mousePressSequence(point.column, point.row))
        },
        release(point) {
            activeProcess.write(mouseReleaseSequence(point.column, point.row))
        },
        click(point) {
            activeProcess.write(
                mousePressSequence(point.column, point.row) + mouseReleaseSequence(point.column, point.row),
            )
        },
        key(key) {
            activeProcess.write(namedKeySequence(key))
        },
        findText(needle, occurrence = 0) {
            return screen.find(needle, occurrence)
        },
        waitForText,
        waitForTextGone,
        wait(ms) {
            return delay(ms)
        },
        text() {
            return screen.text()
        },
        exit,
        async dispose() {
            dataSubscription()
            screen.dispose()
            try {
                activeProcess.kill()
            } catch {
                // The process may already have exited after a failed assertion.
            }
            await Promise.race([exit, delay(1000)])
            exitSubscription()
        },
    }
}
