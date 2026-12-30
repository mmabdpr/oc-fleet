import { spawn, type ChildProcess } from "node:child_process"
import { accessSync, constants, mkdtempSync, rmSync, statSync } from "node:fs"
import { createRequire } from "node:module"
import { createServer, type AddressInfo } from "node:net"
import { tmpdir } from "node:os"
import { isAbsolute, join } from "node:path"
import type WebSocket from "ws"
import { createEnvironmentUiExecutionGuard, type UiExecutionGuard } from "./ui-execution-guard.ts"

const require = createRequire(import.meta.url)
const NodeWebSocket = require("ws") as typeof WebSocket

const DEFAULT_LAUNCH_TIMEOUT_MS = 15000
const DEFAULT_CONNECT_TIMEOUT_MS = 5000
const MAX_STDERR_CHARS = 4000

export type DesktopGuiTimeouts = {
    launchTimeoutMs: number
    testTimeoutMs: number
    hookTimeoutMs: number
}

/**
 * Computes explicit interaction-test budgets so a slow browser launch always
 * fails inside the host adapter with a named error before the test hook or
 * test timeout fires.
 */
export function desktopGuiTimeouts(launchTimeoutMs: number): DesktopGuiTimeouts {
    return {
        launchTimeoutMs,
        testTimeoutMs: launchTimeoutMs + 30000,
        hookTimeoutMs: launchTimeoutMs + 30000,
    }
}

export class DesktopGuiHostUnavailableError extends Error {
    constructor(message: string) {
        super(message)
        this.name = "DesktopGuiHostUnavailableError"
    }
}

const KEYBOARD_KEYS = {
    PageUp: 33,
    PageDown: 34,
    End: 35,
    Home: 36,
    ArrowUp: 38,
    ArrowDown: 40,
} as const

export type KeyboardKeyName = keyof typeof KEYBOARD_KEYS

export type DesktopGuiPoint = { x: number; y: number }

export type DesktopGuiHost = {
    navigate(url: string): Promise<void>
    waitForKey(key: string, timeoutMs?: number): Promise<void>
    exists(key: string): Promise<boolean>
    text(key: string): Promise<string>
    attribute(key: string, name: string): Promise<string | null>
    rect(key: string): Promise<DesktopGuiPoint & { width: number; height: number }>
    cardOrder(columnId: string): Promise<string[]>
    evaluate<T>(expression: string): Promise<T>
    screenshot(): Promise<string>
    pressKey(key: string): Promise<void>
    releaseKey(key: string): Promise<void>
    clickKey(key: string): Promise<void>
    /** Sends a real mouse-wheel gesture over the element's center (CDP, not a synthetic DOM event). */
    wheelKey(key: string, deltaY: number): Promise<void>
    /** Moves keyboard focus to the element so the next real key press reaches it. */
    focusKey(key: string): Promise<void>
    /** Sends a real keyboard key press (CDP key events, not a synthetic DOM event) to the focused element. */
    pressKeyboard(name: KeyboardKeyName): Promise<void>
    typeText(text: string): Promise<void>
    close(): Promise<void>
}

export type ChromeHostOptions = {
    executable?: string
    timeoutMs?: number
    connectTimeoutMs?: number
    commandTimeoutMs?: number
    width?: number
    height?: number
    /** Opt-in CSS-pixel viewport applied through CDP; the window-size flag alone does not guarantee CSS pixels. */
    viewport?: { width: number; height: number }
    env?: Record<string, string | undefined>
    platform?: NodeJS.Platform
    exists?: (path: string) => boolean
    uiExecutionGuard?: UiExecutionGuard
}

const CHROME_CANDIDATES: Record<string, string[]> = {
    darwin: [
        "/Applications/Google Chrome Dev.app/Contents/MacOS/Google Chrome Dev",
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/Applications/Chromium.app/Contents/MacOS/Chromium",
    ],
    linux: [
        "/usr/bin/google-chrome",
        "/usr/bin/google-chrome-stable",
        "/usr/bin/chromium",
        "/usr/bin/chromium-browser",
    ],
}

/** True when the path is a regular file the current user can execute (directories and non-executable files are rejected). */
export function isExecutableFile(path: string): boolean {
    try {
        if (!statSync(path).isFile()) return false
        accessSync(path, constants.X_OK)
        return true
    } catch {
        return false
    }
}

/** Resolves the real Chromium-family browser executable for the GUI host path. */
export function findChromeExecutable(
    platform: NodeJS.Platform = process.platform,
    env: Record<string, string | undefined> = process.env,
    exists: (path: string) => boolean = isExecutableFile,
): string | undefined {
    for (const override of [env.OPENCODE_GUI_BROWSER, env.CHROME_PATH]) {
        if (override && isAbsolute(override) && exists(override)) return override
    }
    for (const candidate of CHROME_CANDIDATES[platform] ?? []) {
        if (exists(candidate)) return candidate
    }
    return undefined
}

export function supportsRealDesktopGuiHost(
    platform: NodeJS.Platform = process.platform,
    env: Record<string, string | undefined> = process.env,
    exists: (path: string) => boolean = isExecutableFile,
): boolean {
    return findChromeExecutable(platform, env, exists) !== undefined
}

function freePort(): Promise<number> {
    return new Promise((resolve) => {
        const server = createServer()
        server.listen(0, "127.0.0.1", () => {
            const address = server.address() as AddressInfo
            server.close(() => resolve(address.port))
        })
    })
}

export type CdpTarget = { type?: string; webSocketDebuggerUrl?: string }
type CdpResponse = { id?: number; result: Record<string, unknown>; error?: { message?: string } }

/** Selects the first page target WebSocket URL from a CDP target list. */
export function findPageWebSocketUrl(targets: CdpTarget[]): string | undefined {
    const page = targets.find((target) => target.type === "page" && target.webSocketDebuggerUrl)
    return page?.webSocketDebuggerUrl
}

export type CdpHttpResponse = { ok: boolean; json(): Promise<unknown> }
export type CdpHttp = (url: string) => Promise<CdpHttpResponse>

/** Fetches the CDP debugging target list, returning undefined for error statuses. */
export async function probeCdpTargets(port: number, http: CdpHttp = fetch): Promise<CdpTarget[] | undefined> {
    const response = await http(`http://127.0.0.1:${port}/json/list`)
    if (!response.ok) return undefined
    return (await response.json()) as CdpTarget[]
}

export type PageTargetWaitOptions = {
    probe?: (port: number) => Promise<CdpTarget[] | undefined>
    pollIntervalMs?: number
    sleep?: (ms: number) => Promise<void>
    now?: () => number
}

/** Waits for the browser host to expose a page target, bounded by timeoutMs. */
export async function waitForPageTarget(
    port: number,
    timeoutMs: number,
    child: Pick<ChildProcess, "exitCode" | "signalCode">,
    options: PageTargetWaitOptions = {},
): Promise<string> {
    const probe = options.probe ?? probeCdpTargets
    const pollIntervalMs = options.pollIntervalMs ?? 100
    const sleep = options.sleep ?? ((ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)))
    const now = options.now ?? Date.now
    const deadline = now() + timeoutMs
    while (now() < deadline) {
        if (child.exitCode !== null || child.signalCode !== null) {
            throw new DesktopGuiHostUnavailableError("browser host exited before debugging target")
        }
        let targets: CdpTarget[] | undefined
        try {
            targets = await probe(port)
        } catch {
            // The debugging endpoint is not listening yet.
            targets = undefined
        }
        if (targets) {
            const wsUrl = findPageWebSocketUrl(targets)
            if (wsUrl) return wsUrl
        }
        await sleep(pollIntervalMs)
    }
    throw new DesktopGuiHostUnavailableError("browser host did not expose a page target")
}

export type TerminableProcess = {
    exitCode: number | null
    signalCode: NodeJS.Signals | null
    once(event: "exit", listener: () => void): unknown
    off(event: "exit", listener: () => void): unknown
    kill(signal: NodeJS.Signals): boolean
}

export type ProcessTerminationOptions = {
    gracefulTimeoutMs?: number
    forceTimeoutMs?: number
}

function waitForExit(child: TerminableProcess, timeoutMs: number): Promise<boolean> {
    if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve(true)
    return new Promise<boolean>((resolve) => {
        const onExit = () => {
            clearTimeout(timer)
            resolve(true)
        }
        const timer = setTimeout(() => {
            child.off("exit", onExit)
            resolve(false)
        }, timeoutMs)
        child.once("exit", onExit)
    })
}

/** Terminates a browser host process with graceful shutdown and force-kill escalation. */
export async function terminateProcess(
    child: TerminableProcess,
    options: ProcessTerminationOptions = {},
): Promise<void> {
    const gracefulTimeoutMs = options.gracefulTimeoutMs ?? 5000
    const forceTimeoutMs = options.forceTimeoutMs ?? 2000
    if (child.exitCode !== null || child.signalCode !== null) return
    child.kill("SIGTERM")
    if (await waitForExit(child, gracefulTimeoutMs)) return
    child.kill("SIGKILL")
    if (await waitForExit(child, forceTimeoutMs)) return
    throw new Error("browser host process did not exit")
}

export type ProfileRemovalOptions = {
    attempts?: number
    retryDelayMs?: number
    remove?: (profile: string) => void
    sleep?: (ms: number) => Promise<void>
}

/** Removes an isolated browser profile directory, retrying transient filesystem errors. */
export async function removeProfileDirectory(profile: string, options: ProfileRemovalOptions = {}): Promise<void> {
    const attempts = options.attempts ?? 20
    const retryDelayMs = options.retryDelayMs ?? 100
    const remove =
        options.remove ??
        ((path: string) => {
            rmSync(path, { recursive: true, force: true })
        })
    const sleep = options.sleep ?? ((ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms)))
    let lastError: unknown
    for (let attempt = 0; attempt < attempts; attempt += 1) {
        try {
            remove(profile)
            return
        } catch (error) {
            lastError = error
            if (attempt + 1 < attempts) await sleep(retryDelayMs)
        }
    }
    throw lastError
}

export type BrowserHostCleanup = {
    closeSocket(): void
    terminate(): Promise<void>
    removeProfile(): Promise<void>
}

/**
 * Runs browser host teardown in order. The profile is removed only after the
 * browser exit is confirmed, so a failed termination is reported as itself and
 * never deletes files under a live process.
 */
export async function cleanupBrowserHost(steps: BrowserHostCleanup): Promise<void> {
    try {
        steps.closeSocket()
    } catch {
        // The browser socket is already closed.
    }
    await steps.terminate()
    await steps.removeProfile()
}

/**
 * Closes every host and server a suite opened, even when an earlier close
 * fails, then reports all failures in order. Stopping at the first failure
 * would leave the remaining browsers running after the test run ends.
 */
export async function closeAll(resources: readonly ({ close(): Promise<void> } | undefined)[]): Promise<void> {
    const results = await Promise.allSettled(resources.map(async (resource) => resource?.close()))
    const failures: unknown[] = results.flatMap((result) => (result.status === "rejected" ? [result.reason] : []))
    if (failures.length > 0) {
        throw new AggregateError(failures, `teardown failed: ${failures.map(String).join("; ")}`)
    }
}

function selectorFor(key: string): string {
    return `[data-key="${key.replaceAll('"', '\\"')}"]`
}

function failureMessage(message: string, stderrOutput: string): string {
    const detail = stderrOutput.trim()
    return detail === "" ? message : `${message}: ${detail}`
}

/** Sends one CDP command through the browser host connection. */
export type CdpSend = (method: string, params?: Record<string, unknown>) => Promise<unknown>

/**
 * Applies an opt-in CSS-pixel viewport through CDP. Chromium's window-size
 * flag does not guarantee CSS viewport pixels, and omitting the viewport sends
 * nothing so default launches keep the browser's own sizing.
 */
export async function applyViewport(send: CdpSend, viewport?: { width: number; height: number }): Promise<void> {
    if (!viewport) return
    await send("Emulation.setDeviceMetricsOverride", {
        width: viewport.width,
        height: viewport.height,
        deviceScaleFactor: 1,
        mobile: false,
    })
}

/** Launches a real Chromium-family browser over the Chrome DevTools Protocol. */
export async function launchChromeGuiHost(options: ChromeHostOptions = {}): Promise<DesktopGuiHost> {
    const guard = options.uiExecutionGuard ?? createEnvironmentUiExecutionGuard()
    await guard.assertAllowed("browser")
    const platform = options.platform ?? process.platform
    const env = options.env ?? process.env
    const executable = options.executable ?? findChromeExecutable(platform, env, options.exists)
    if (!executable) {
        throw new DesktopGuiHostUnavailableError(
            "no Chrome or Chromium executable found; set OPENCODE_GUI_BROWSER or CHROME_PATH to the browser executable",
        )
    }
    const timeoutMs = options.timeoutMs ?? DEFAULT_LAUNCH_TIMEOUT_MS
    const connectTimeoutMs = options.connectTimeoutMs ?? DEFAULT_CONNECT_TIMEOUT_MS
    const commandTimeoutMs = options.commandTimeoutMs ?? 5000
    const width = options.width ?? 1280
    const height = options.height ?? 900
    const profile = mkdtempSync(join(tmpdir(), "oc-fleet-gui-"))
    const port = await freePort()
    let stderrOutput = ""
    const child = spawn(
        executable,
        [
            "--headless=new",
            `--remote-debugging-port=${port}`,
            `--user-data-dir=${profile}`,
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-gpu",
            "--disable-dev-shm-usage",
            "--disable-extensions",
            "--disable-background-networking",
            "--disable-component-update",
            "--disable-sync",
            "--disable-default-apps",
            "--mute-audio",
            "--hide-scrollbars",
            `--window-size=${width},${height}`,
            "about:blank",
        ],
        { stdio: ["ignore", "ignore", "pipe"] },
    )
    const stderr = child.stderr
    stderr.on("data", (chunk: Buffer) => {
        stderrOutput = (stderrOutput + chunk.toString("utf8")).slice(-MAX_STDERR_CHARS)
    })

    let ws: WebSocket | undefined
    let nextId = 1
    let spawnFailed = false
    const pending = new Map<
        number,
        { resolve: (value: Record<string, unknown>) => void; reject: (reason: unknown) => void }
    >()
    const spawnFailure = new Promise<never>((_, reject) => {
        child.once("error", () => {
            spawnFailed = true
            reject(new DesktopGuiHostUnavailableError("browser host failed to start"))
        })
    })
    const cleanup = () =>
        cleanupBrowserHost({
            closeSocket: () => ws?.close(),
            terminate: () => (spawnFailed ? Promise.resolve() : terminateProcess(child)),
            removeProfile: () => removeProfileDirectory(profile),
        })
    try {
        const wsUrl = await Promise.race([waitForPageTarget(port, timeoutMs, child), spawnFailure])
        const socket = new NodeWebSocket(wsUrl)
        ws = socket
        await new Promise<void>((resolve, reject) => {
            const timer = setTimeout(() => {
                reject(new DesktopGuiHostUnavailableError("browser CDP socket timed out"))
            }, connectTimeoutMs)
            socket.once("open", () => {
                clearTimeout(timer)
                resolve()
            })
            socket.once("error", () => {
                clearTimeout(timer)
                reject(new DesktopGuiHostUnavailableError("browser CDP socket failed"))
            })
        })
        const failPending = () => {
            for (const waiter of pending.values()) {
                waiter.reject(new DesktopGuiHostUnavailableError("browser CDP socket closed"))
            }
            pending.clear()
        }
        socket.on("close", failPending)
        socket.on("error", failPending)
        socket.on("message", (data) => {
            const text = (data as Buffer).toString("utf8")
            const message = JSON.parse(text) as CdpResponse
            if (typeof message.id !== "number") return
            const waiter = pending.get(message.id) as {
                resolve: (value: Record<string, unknown>) => void
                reject: (reason: unknown) => void
            }
            pending.delete(message.id)
            if (message.error) waiter.reject(new Error(message.error.message))
            else waiter.resolve(message.result)
        })
        const send = (method: string, params: Record<string, unknown> = {}): Promise<Record<string, unknown>> => {
            const id = nextId
            nextId += 1
            return new Promise((resolve, reject) => {
                const timer = setTimeout(() => {
                    reject(new DesktopGuiHostUnavailableError(`browser CDP command timed out: ${method}`))
                }, commandTimeoutMs)
                pending.set(id, {
                    resolve: (value) => {
                        clearTimeout(timer)
                        resolve(value)
                    },
                    reject: (reason) => {
                        clearTimeout(timer)
                        reject(reason)
                    },
                })
                ws?.send(JSON.stringify({ id, method, params }))
            })
        }
        const evaluate = async <T>(expression: string): Promise<T> => {
            const result = await send("Runtime.evaluate", {
                expression,
                returnByValue: true,
                awaitPromise: true,
            })
            if (result.exceptionDetails) {
                throw new Error("browser evaluation failed")
            }
            const remote = result.result as { value?: T }
            return remote.value as T
        }
        const waitForExpression = async (expression: string, waitMs = timeoutMs): Promise<void> => {
            const deadline = Date.now() + waitMs
            while (Date.now() < deadline) {
                if (await evaluate<boolean>(`Boolean(${expression})`)) return
                await new Promise((resolve) => setTimeout(resolve, 50))
            }
            throw new Error(`browser condition timed out: ${expression}`)
        }
        const measureRect = async (key: string): Promise<DesktopGuiPoint & { width: number; height: number }> => {
            const value = await evaluate<{ x: number; y: number; width: number; height: number } | null>(
                `(() => { const el = document.querySelector(${JSON.stringify(selectorFor(key))}); if (!el) return null; const r = el.getBoundingClientRect(); return { x: r.x, y: r.y, width: r.width, height: r.height }; })()`,
            )
            if (!value) throw new Error(`browser element not found: ${key}`)
            return value
        }
        const center = async (key: string): Promise<DesktopGuiPoint> => {
            const box = await measureRect(key)
            return { x: box.x + box.width / 2, y: box.y + box.height / 2 }
        }
        const mouse = (type: string, point: DesktopGuiPoint, extra: Record<string, unknown> = {}) =>
            send("Input.dispatchMouseEvent", { type, x: point.x, y: point.y, ...extra })
        await send("Runtime.enable")
        await send("Page.enable")
        await applyViewport(send, options.viewport)

        return {
            async navigate(url) {
                const token = `nav-${nextId}`
                nextId += 1
                await send("Page.addScriptToEvaluateOnNewDocument", {
                    source: `globalThis.__fleetNavigationToken = ${JSON.stringify(token)};`,
                })
                await send("Page.navigate", { url })
                await waitForExpression(
                    `globalThis.__fleetNavigationToken === ${JSON.stringify(token)} && globalThis.__fleetHost && globalThis.__fleetHost.ready === true`,
                )
                const error = await evaluate<string | undefined>(
                    "globalThis.__fleetHost && globalThis.__fleetHost.error",
                )
                if (error) throw new Error(`browser GUI host failed: ${error}`)
            },
            async waitForKey(key, waitMs = timeoutMs) {
                await waitForExpression(`document.querySelector(${JSON.stringify(selectorFor(key))}) !== null`, waitMs)
            },
            async exists(key) {
                return evaluate<boolean>(`document.querySelector(${JSON.stringify(selectorFor(key))}) !== null`)
            },
            async text(key) {
                const value = await evaluate<string | null>(
                    `(() => { const el = document.querySelector(${JSON.stringify(selectorFor(key))}); return el ? (el.textContent || "") : null; })()`,
                )
                if (value === null) throw new Error(`browser element not found: ${key}`)
                return value
            },
            async attribute(key, name) {
                return evaluate<string | null>(
                    `(() => { const el = document.querySelector(${JSON.stringify(selectorFor(key))}); return el ? el.getAttribute(${JSON.stringify(name)}) : null; })()`,
                )
            },
            async rect(key) {
                return measureRect(key)
            },
            async cardOrder(columnId) {
                return evaluate<string[]>(
                    `(() => { const col = document.querySelector(${JSON.stringify(selectorFor(`fleet-column-${columnId}`))}); if (!col) return []; return Array.from(col.querySelectorAll("[data-key]")).map((el) => el.getAttribute("data-key") || "").filter((key) => /^fleet-card-T-\\d+$/.test(key)).map((key) => key.slice("fleet-card-".length)); })()`,
                )
            },
            async evaluate<T>(expression: string) {
                return evaluate<T>(expression)
            },
            async screenshot() {
                const size = await evaluate<{ width: number; height: number }>(
                    "({ width: Math.max(document.documentElement.scrollWidth, document.documentElement.clientWidth), height: Math.max(document.documentElement.scrollHeight, document.documentElement.clientHeight) })",
                )
                const result = await send("Page.captureScreenshot", {
                    format: "png",
                    captureBeyondViewport: true,
                    clip: { x: 0, y: 0, width: size.width, height: size.height, scale: 1 },
                })
                const data = result.data
                if (typeof data !== "string") throw new Error("browser screenshot failed")
                return data
            },
            async pressKey(key) {
                const point = await center(key)
                await mouse("mouseMoved", point, { button: "none", buttons: 0 })
                await mouse("mousePressed", point, { button: "left", buttons: 1, clickCount: 1 })
            },
            async releaseKey(key) {
                const point = await center(key)
                await mouse("mouseReleased", point, { button: "left", buttons: 0, clickCount: 1 })
            },
            async clickKey(key) {
                const point = await center(key)
                await mouse("mouseMoved", point, { button: "none", buttons: 0 })
                await mouse("mousePressed", point, { button: "left", buttons: 1, clickCount: 1 })
                await mouse("mouseReleased", point, { button: "left", buttons: 0, clickCount: 1 })
            },
            async wheelKey(key, deltaY) {
                const point = await center(key)
                await mouse("mouseMoved", point, { button: "none", buttons: 0 })
                await mouse("mouseWheel", point, { deltaX: 0, deltaY })
            },
            async focusKey(key) {
                const focused = await evaluate<boolean>(
                    `(() => { const el = document.querySelector(${JSON.stringify(selectorFor(key))}); if (!el) return false; el.focus(); return document.activeElement === el })()`,
                )
                if (!focused) throw new Error(`browser element cannot take focus: ${key}`)
            },
            async pressKeyboard(name) {
                const event = { key: name, code: name, windowsVirtualKeyCode: KEYBOARD_KEYS[name] }
                // keyDown (not rawKeyDown) runs the browser's default scroll action for navigation keys.
                await send("Input.dispatchKeyEvent", { type: "keyDown", ...event })
                await send("Input.dispatchKeyEvent", { type: "keyUp", ...event })
            },
            async typeText(text) {
                await send("Input.insertText", { text })
            },
            async close() {
                await cleanup()
            },
        }
    } catch (error) {
        await cleanup()
        if (error instanceof DesktopGuiHostUnavailableError) {
            throw new DesktopGuiHostUnavailableError(failureMessage(error.message, stderrOutput))
        }
        throw error
    }
}
