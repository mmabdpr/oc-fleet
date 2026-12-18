import { execFileSync } from "node:child_process"
import pty from "@lydell/node-pty"

export type TerminalExit = {
    exitCode: number
    signal?: number
}

export type TerminalSpawnOptions = {
    command: string
    args: readonly string[]
    cwd: string
    env: Readonly<Record<string, string | undefined>>
    cols: number
    rows: number
}

/**
 * Owned termination request for a process attached to a real pseudoterminal.
 * The adapter below is the only place that knows about PTY signals.
 */
export type TerminalKillMode = "graceful" | "force"

export type TerminalProcess = {
    write(data: string): void
    onData(listener: (data: string) => void): () => void
    onExit(listener: (event: TerminalExit) => void): () => void
    kill(mode: TerminalKillMode): void
    dispose(): void
}

export type SpawnTerminalProcess = (options: TerminalSpawnOptions) => TerminalProcess

/**
 * Narrow owned view of the node-pty child object. Keeping the surface minimal
 * lets the adapter track exit state and guard kill calls without exposing the
 * third-party API to the rest of the harness.
 */
export type NodePtyChild = {
    readonly pid: number
    write(data: string): void
    onData(listener: (data: string) => void): { dispose(): void }
    onExit(listener: (event: TerminalExit) => void): { dispose(): void }
    kill(signal?: string): void
}

export type ProcessIdentityReader = (pid: number) => string | undefined

/**
 * Build an identity token from the process start time reported by `ps`. The
 * start time is assigned when the process is created and remains stable across
 * exec, so a reused PID receives a different token. `ps` reports start times
 * with one-second precision; reusing a PID within the same second would require
 * the operating system to cycle through its entire PID space in that second.
 */
export function parseProcessIdentity(pid: number, psOutput: string): string | undefined {
    const startTime = psOutput.trim()
    return startTime.length > 0 ? `${pid}:${startTime}` : undefined
}

/**
 * Read the current identity of a POSIX process. The identity is used only to
 * decide whether signaling a PID is safe; a missing process or a failed lookup
 * returns undefined so the adapter errs on the side of not signaling.
 */
export function readProcessIdentity(pid: number): string | undefined {
    try {
        const output = execFileSync("ps", ["-p", String(pid), "-o", "lstart="], {
            encoding: "utf8",
            env: { ...process.env, LC_ALL: "C" },
            stdio: ["ignore", "pipe", "ignore"],
        })
        return parseProcessIdentity(pid, output)
    } catch {
        return undefined
    }
}

/**
 * Map the owned kill mode to the signal argument accepted by node-pty.
 * node-pty rejects every signal on Windows and terminates the attached process
 * when no signal is passed, so Windows receives an explicit undefined signal.
 */
export function nodePtyKillSignal(
    platform: NodeJS.Platform,
    mode: TerminalKillMode,
): "SIGTERM" | "SIGKILL" | undefined {
    if (platform === "win32") return undefined
    return mode === "force" ? "SIGKILL" : "SIGTERM"
}

/**
 * Wrap a node-pty child in the owned terminal process port. The wrapper records
 * exit as soon as the PTY reports it and makes a later kill a no-op. On POSIX,
 * node-pty reaps the child on a native thread before notifying JavaScript and
 * may wait up to 200 ms for the PTY to close, so the saved PID can be reused
 * while the wrapper still believes the process is running. The wrapper therefore
 * captures the process identity at spawn and verifies it immediately before
 * signaling, skipping the signal when the PID is gone or belongs to another
 * process. Windows termination is signal-free in node-pty, so it needs no
 * identity check.
 */
export function createTerminalProcess(
    child: NodePtyChild,
    platform: NodeJS.Platform,
    readIdentity: ProcessIdentityReader = readProcessIdentity,
): TerminalProcess {
    let exited = false
    const spawnedIdentity = platform === "win32" ? undefined : readIdentity(child.pid)
    const exitListeners = new Set<(event: TerminalExit) => void>()
    const exitSubscription = child.onExit((event) => {
        exited = true
        for (const listener of [...exitListeners]) listener(event)
    })

    return {
        write(data) {
            child.write(data)
        },
        onData(listener) {
            const subscription = child.onData(listener)
            return () => subscription.dispose()
        },
        onExit(listener) {
            exitListeners.add(listener)
            return () => exitListeners.delete(listener)
        },
        kill(mode) {
            if (exited) return
            if (platform !== "win32") {
                if (spawnedIdentity === undefined) return
                if (readIdentity(child.pid) !== spawnedIdentity) return
            }
            child.kill(nodePtyKillSignal(platform, mode))
        },
        dispose() {
            exitSubscription.dispose()
            exitListeners.clear()
        },
    }
}

export const spawnNodePtyProcess: SpawnTerminalProcess = (options) => {
    const child = pty.spawn(options.command, [...options.args], {
        name: "xterm-256color",
        cols: options.cols,
        rows: options.rows,
        cwd: options.cwd,
        env: { ...options.env },
    })

    return createTerminalProcess(child, process.platform)
}
