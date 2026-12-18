import { mkdtempSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath, pathToFileURL } from "node:url"
import pty from "@lydell/node-pty"
import {
    SUPERVISOR_CONFIG_ENV,
    createSupervisorChannel,
    type SupervisorChannel,
    type SupervisorConfig,
} from "./pty-supervisor.ts"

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
 * The adapter below is the only place that knows about PTY termination.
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
 * Owned termination port. POSIX implementations send a command over the
 * supervisor control channel; the Windows implementation calls node-pty's
 * handle-based ConPTY termination path.
 */
export type TerminalTermination = {
    terminate(mode: TerminalKillMode): void
    dispose(): void
}

/**
 * Narrow owned view of the node-pty child object. It intentionally exposes no
 * numeric PID so termination can never fall back to signaling a reused PID.
 */
export type NodePtyChild = {
    write(data: string): void
    onData(listener: (data: string) => void): { dispose(): void }
    onExit(listener: (event: TerminalExit) => void): { dispose(): void }
    kill(signal?: string): void
}

export type NodePtySpawnOptions = {
    name: string
    cols: number
    rows: number
    cwd: string
    env: { [key: string]: string | undefined }
    useConptyDll?: boolean
}

export type NodePtySpawner = (command: string, args: readonly string[], options: NodePtySpawnOptions) => NodePtyChild

export type SpawnTerminalProcessDeps = {
    platform: NodeJS.Platform
    spawnPty: NodePtySpawner
    createChannel: (socketPath: string) => SupervisorChannel
}

const SUPERVISOR_ENTRY = pathToFileURL(resolve(dirname(fileURLToPath(import.meta.url)), "pty-supervisor.ts")).href
const SUPERVISOR_BOOTSTRAP = [
    `const module = await import(${JSON.stringify(SUPERVISOR_ENTRY)})`,
    "module.runSupervisorFromEnv(process.env, module.createNodeSupervisorRuntime({",
    "exit: (code) => process.exit(code),",
    "killSelf: (signal) => process.kill(process.pid, signal),",
    "}))",
].join("\n")

/**
 * Build the node-pty spawn options. Windows selects the bundled ConPTY
 * implementation (`useConptyDll`), which terminates through process handles
 * instead of the default console PID enumeration path.
 */
export function nodePtySpawnOptions(options: TerminalSpawnOptions, platform: NodeJS.Platform): NodePtySpawnOptions {
    const spawnOptions: NodePtySpawnOptions = {
        name: "xterm-256color",
        cols: options.cols,
        rows: options.rows,
        cwd: options.cwd,
        env: { ...options.env },
    }
    if (platform === "win32") return { ...spawnOptions, useConptyDll: true }
    return spawnOptions
}

export function createTerminalProcess(child: NodePtyChild, termination: TerminalTermination): TerminalProcess {
    let exited = false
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
            termination.terminate(mode)
        },
        dispose() {
            exitSubscription.dispose()
            termination.dispose()
            exitListeners.clear()
        },
    }
}

function spawnWindowsProcess(options: TerminalSpawnOptions, deps: SpawnTerminalProcessDeps): TerminalProcess {
    const child = deps.spawnPty(options.command, [...options.args], nodePtySpawnOptions(options, "win32"))
    return createTerminalProcess(child, {
        terminate() {
            child.kill()
        },
        dispose() {},
    })
}

function spawnPosixProcess(options: TerminalSpawnOptions, deps: SpawnTerminalProcessDeps): TerminalProcess {
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-pty-"))
    const socketPath = join(directory, "control.sock")
    const channel = deps.createChannel(socketPath)
    const config: SupervisorConfig = {
        command: options.command,
        args: [...options.args],
        cwd: options.cwd,
        socketPath,
    }
    const spawnOptions = nodePtySpawnOptions(options, deps.platform)
    spawnOptions.env[SUPERVISOR_CONFIG_ENV] = JSON.stringify(config)
    const child = deps.spawnPty(process.execPath, ["--input-type=module", "-e", SUPERVISOR_BOOTSTRAP], spawnOptions)
    return createTerminalProcess(child, {
        terminate(mode) {
            channel.terminate(mode)
        },
        dispose() {
            channel.dispose()
            rmSync(directory, { recursive: true, force: true })
        },
    })
}

export function createSpawnTerminalProcess(deps: SpawnTerminalProcessDeps): SpawnTerminalProcess {
    return (options) => {
        if (deps.platform === "win32") return spawnWindowsProcess(options, deps)
        return spawnPosixProcess(options, deps)
    }
}

export const spawnNodePtyProcess: SpawnTerminalProcess = createSpawnTerminalProcess({
    platform: process.platform,
    spawnPty: (command, args, options) => pty.spawn(command, [...args], options),
    createChannel: createSupervisorChannel,
})
