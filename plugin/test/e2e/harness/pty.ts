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
}

export type SpawnTerminalProcess = (options: TerminalSpawnOptions) => TerminalProcess

/**
 * Narrow owned view of the node-pty child object. Keeping the surface minimal
 * lets the adapter track exit state and guard kill calls without exposing the
 * third-party API to the rest of the harness.
 */
export type NodePtyChild = {
    write(data: string): void
    onData(listener: (data: string) => void): { dispose(): void }
    onExit(listener: (event: TerminalExit) => void): { dispose(): void }
    kill(signal?: string): void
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
 * exit as soon as the PTY reports it and makes a later kill a no-op: node-pty
 * signals its saved numeric PID, which may have been reused after the child
 * exited, so teardown must never signal a process it already saw exit.
 */
export function createTerminalProcess(child: NodePtyChild, platform: NodeJS.Platform): TerminalProcess {
    let exited = false
    const exitListeners = new Set<(event: TerminalExit) => void>()
    child.onExit((event) => {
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
            child.kill(nodePtyKillSignal(platform, mode))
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
