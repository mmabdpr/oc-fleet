import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence, type NamedKey } from "./input.ts"
import {
    spawnNodePtyProcess,
    type SpawnTerminalProcess,
    type TerminalExit,
    type TerminalKillMode,
    type TerminalProcess,
} from "./pty.ts"
import { createTerminalScreen, type ScreenPoint, type TerminalScreen } from "./screen.ts"
import { SYNC_REQUEST, scanSyncOutput } from "./sync.ts"
import { createEnvironmentUiExecutionGuard, type UiExecutionGuard } from "./ui-execution-guard.ts"

export type TuiTerminalHost = {
    screen: TerminalScreen
    write(data: string): void
    press(point: ScreenPoint): void
    release(point: ScreenPoint): void
    click(point: ScreenPoint): void
    key(key: NamedKey): void
    sync(timeoutMs?: number): Promise<void>
    findText(needle: string, occurrence?: number): ScreenPoint | undefined
    waitForText(needle: string, occurrence?: number, timeoutMs?: number): Promise<ScreenPoint>
    waitForTextGone(needle: string, timeoutMs?: number): Promise<void>
    wait(ms: number): Promise<void>
    text(): string
    exit: Promise<TerminalExit>
    dispose(): Promise<void>
}

export type TuiHostScenario = "orchestrator-open" | "orchestrator-return"

export type TuiTerminalHostOptions = {
    cols?: number
    rows?: number
    state?: "populated" | "empty" | "loading" | "error" | "blocked" | "tag-overflow"
    scenario?: TuiHostScenario
    timeoutMs?: number
    gracefulExitMs?: number
    forceKillMs?: number
    statePath?: string
    action?: string
    command?: string
    view?: "panel" | "popup"
}

export type TuiTerminalHostAdapters = {
    spawnProcess?: SpawnTerminalProcess
    createScreen?: (size: { cols: number; rows: number }, writeResponse: (data: string) => void) => TerminalScreen
    uiExecutionGuard?: UiExecutionGuard
}

export function resolveTerminalAdapters(adapters: TuiTerminalHostAdapters): Required<TuiTerminalHostAdapters> {
    return {
        spawnProcess: adapters.spawnProcess ?? spawnNodePtyProcess,
        createScreen: adapters.createScreen ?? createTerminalScreen,
        uiExecutionGuard: adapters.uiExecutionGuard ?? createEnvironmentUiExecutionGuard(),
    }
}

const DEFAULT_COLS = 150
const DEFAULT_ROWS = 45
const DEFAULT_TIMEOUT_MS = 5000
const DEFAULT_GRACEFUL_EXIT_MS = 1000
const DEFAULT_FORCE_KILL_MS = 1000
const POLL_INTERVAL_MS = 20

/**
 * The real-terminal fixture suite is verified on macOS and Linux. On Windows
 * the harness unit, collaboration, and adapter contract tests still run, while
 * the full OpenTUI/ConPTY fixture suite is skipped so the documented gates
 * remain runnable there.
 */
export function supportsRealTerminalHost(platform: NodeJS.Platform): boolean {
    return platform === "darwin" || platform === "linux"
}

function pluginRoot(): string {
    return resolve(dirname(fileURLToPath(import.meta.url)), "../../..")
}

function childEnvironment(
    cols: number,
    rows: number,
    state: string,
    statePath?: string,
    action?: string,
    scenario?: TuiHostScenario,
    command?: string,
    view?: "panel" | "popup",
): Record<string, string | undefined> {
    const env: Record<string, string | undefined> = {
        ...process.env,
        TERM: "xterm-256color",
        COLORTERM: "truecolor",
        TUI_HOST_COLS: String(cols),
        TUI_HOST_ROWS: String(rows),
        TUI_HOST_STATE: state,
    }
    if (statePath) env.TUI_HOST_STATE_PATH = statePath
    if (action) env.TUI_HOST_ACTION = action
    else delete env.TUI_HOST_ACTION
    if (scenario) env.TUI_HOST_SCENARIO = scenario
    else delete env.TUI_HOST_SCENARIO
    if (command) env.TUI_HOST_COMMAND = command
    if (view) env.TUI_HOST_VIEW = view
    return env
}

function delay(ms: number): Promise<void> {
    return new Promise((resolveDelay) => setTimeout(resolveDelay, ms))
}

/**
 * Composition root for the terminal interaction harness: launches the real
 * TUI host fixture under a pseudoterminal, feeds its output through a headless
 * terminal emulator, and sends terminal input bytes back to the process.
 */
export async function launchTuiHost(
    options: TuiTerminalHostOptions = {},
    adapters: TuiTerminalHostAdapters = {},
): Promise<TuiTerminalHost> {
    const cols = options.cols ?? DEFAULT_COLS
    const rows = options.rows ?? DEFAULT_ROWS
    const state = options.state ?? "populated"
    const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS
    const gracefulExitMs = options.gracefulExitMs ?? DEFAULT_GRACEFUL_EXIT_MS
    const forceKillMs = options.forceKillMs ?? DEFAULT_FORCE_KILL_MS
    const { spawnProcess, createScreen, uiExecutionGuard } = resolveTerminalAdapters(adapters)
    await uiExecutionGuard.assertAllowed("terminal")
    const root = pluginRoot()
    // The bun package installs the native executable at bin/bun.exe on every
    // platform, including Windows; the node_modules/.bin entry is a batch shim
    // there and cannot be launched directly through ConPTY.
    const bunBinary = resolve(root, "node_modules", "bun", "bin", "bun.exe")
    const fixture = resolve(root, "test", "e2e", "fixtures", "tui-host.tsx")

    const processRef: { current?: TerminalProcess } = {}
    const pendingResponses: string[] = []
    const screen = createScreen({ cols, rows }, (data) => {
        if (processRef.current) processRef.current.write(data)
        else pendingResponses.push(data)
    })
    let activeProcess: TerminalProcess
    try {
        activeProcess = await spawnProcess({
            command: bunBinary,
            args: ["--preload", "@opentui/solid/preload", fixture],
            cwd: root,
            env: childEnvironment(
                cols,
                rows,
                state,
                options.statePath,
                options.action,
                options.scenario,
                options.command,
                options.view,
            ),
            cols,
            rows,
        })
    } catch (error) {
        screen.dispose()
        throw error
    }
    processRef.current = activeProcess
    for (const response of pendingResponses) activeProcess.write(response)
    pendingResponses.length = 0

    let exited: TerminalExit | undefined
    let resolveExit!: (event: TerminalExit) => void
    const exit = new Promise<TerminalExit>((resolveExitPromise) => {
        resolveExit = resolveExitPromise
    })
    let ackBuffer = ""
    let ackCount = 0
    const dataSubscription = activeProcess.onData((data) => {
        const scan = scanSyncOutput(ackBuffer + data)
        ackBuffer = scan.pending
        ackCount += scan.acks
        if (scan.output) screen.feed(scan.output)
    })
    const exitSubscription = activeProcess.onExit((event) => {
        exited = event
        resolveExit(event)
    })

    const flushAndFind = async (needle: string, occurrence: number): Promise<ScreenPoint | undefined> => {
        await screen.flush()
        return screen.find(needle, occurrence)
    }

    const waitForExit = async (waitMs: number): Promise<boolean> => {
        if (exited) return true
        return await Promise.race([exit.then(() => true), delay(waitMs).then(() => false)])
    }

    const killIfRunning = (mode: TerminalKillMode): void => {
        if (exited) return
        try {
            activeProcess.kill(mode)
        } catch {
            // The process may already have exited after a failed assertion.
        }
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
            if (exited) {
                throw new Error(
                    `TUI host exited with code ${exited.exitCode} while waiting for "${needle}" to disappear.\n${screen.text()}`,
                )
            }
            if (Date.now() >= deadline) {
                throw new Error(`Timed out waiting for "${needle}" to disappear.\n${screen.text()}`)
            }
            await delay(POLL_INTERVAL_MS)
        }
    }

    const sync = async (waitTimeoutMs = timeoutMs): Promise<void> => {
        const target = ackCount + 1
        activeProcess.write(SYNC_REQUEST)
        const deadline = Date.now() + waitTimeoutMs
        for (;;) {
            if (ackCount >= target) return
            if (exited) {
                throw new Error(
                    `TUI host exited with code ${exited.exitCode} while waiting for a frame sync.\n${screen.text()}`,
                )
            }
            if (Date.now() >= deadline) {
                throw new Error(`Timed out waiting for a TUI frame sync.\n${screen.text()}`)
            }
            await delay(POLL_INTERVAL_MS)
        }
    }

    let disposePromise: Promise<void> | undefined
    const shutdown = async (): Promise<void> => {
        killIfRunning("graceful")
        let failure: string | undefined
        if (!(await waitForExit(gracefulExitMs))) {
            killIfRunning("force")
            if (!(await waitForExit(forceKillMs))) {
                failure = `TUI host process did not exit after forced kill.\n${screen.text()}`
            }
        }
        dataSubscription()
        exitSubscription()
        activeProcess.dispose()
        screen.dispose()
        if (failure !== undefined) throw new Error(failure)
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
        sync,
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
        dispose() {
            disposePromise ??= shutdown()
            return disposePromise
        },
    }
}
