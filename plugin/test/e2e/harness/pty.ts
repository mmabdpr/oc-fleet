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
 * Narrow owned port over a process attached to a real pseudoterminal.
 * The adapter below is the only place that knows about the PTY library.
 */
export type TerminalSignal = "SIGTERM" | "SIGKILL"

export type TerminalProcess = {
    write(data: string): void
    onData(listener: (data: string) => void): () => void
    onExit(listener: (event: TerminalExit) => void): () => void
    kill(signal?: TerminalSignal): void
}

export type SpawnTerminalProcess = (options: TerminalSpawnOptions) => TerminalProcess

export const spawnNodePtyProcess: SpawnTerminalProcess = (options) => {
    const process = pty.spawn(options.command, [...options.args], {
        name: "xterm-256color",
        cols: options.cols,
        rows: options.rows,
        cwd: options.cwd,
        env: { ...options.env },
    })

    return {
        write(data) {
            process.write(data)
        },
        onData(listener) {
            const subscription = process.onData(listener)
            return () => subscription.dispose()
        },
        onExit(listener) {
            const subscription = process.onExit(({ exitCode, signal }) => {
                listener({ exitCode, signal })
            })
            return () => subscription.dispose()
        },
        kill(signal) {
            process.kill(signal)
        },
    }
}
