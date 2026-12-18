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

export const spawnNodePtyProcess: SpawnTerminalProcess = (options) => {
    const child = pty.spawn(options.command, [...options.args], {
        name: "xterm-256color",
        cols: options.cols,
        rows: options.rows,
        cwd: options.cwd,
        env: { ...options.env },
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
            const subscription = child.onExit(({ exitCode, signal }) => {
                listener({ exitCode, signal })
            })
            return () => subscription.dispose()
        },
        kill(mode) {
            child.kill(nodePtyKillSignal(process.platform, mode))
        },
    }
}
