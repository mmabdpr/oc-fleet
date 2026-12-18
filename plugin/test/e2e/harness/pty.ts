import { randomUUID } from "node:crypto"
import { mkdtempSync, rmSync } from "node:fs"
import { constants as osConstants, tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath, pathToFileURL } from "node:url"
import pty from "@lydell/node-pty"
import {
    SUPERVISOR_CONFIG_ENV,
    createSupervisorChannel,
    type SupervisorChannel,
    type SupervisorConfig,
    type SupervisorExitStatus,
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

export type SpawnTerminalProcess = (options: TerminalSpawnOptions) => Promise<TerminalProcess>

/**
 * Owned termination port. Termination commands travel over the supervisor
 * control channel on every platform, so the harness never signals a numeric
 * node-pty PID.
 */
export type TerminalTermination = {
    terminate(mode: TerminalKillMode): void
    dispose(): void
}

/**
 * Owned exit-status port for a supervised child. The supervisor reports the
 * target's actual exit code or terminating signal over its control channel.
 */
export type TerminalExitPort = {
    onExit(listener: (status: SupervisorExitStatus) => void): () => void
    onDisconnect(listener: () => void): () => void
    isConnected(): boolean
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

export type ControlEndpoint = {
    socketPath: string
    cleanup(): void
}

export type ControlSocketDirectory = {
    directory: string
    socketPath: string
}

export type ControlDirectoryOptions = {
    roots?: readonly string[]
    createTempDirectory?: (prefix: string) => string
    removeDirectory?: (directory: string) => void
}

export type SpawnTerminalProcessDeps = {
    platform: NodeJS.Platform
    spawnPty: NodePtySpawner
    createChannel: (socketPath: string) => Promise<SupervisorChannel>
    createEndpoint?: (platform: NodeJS.Platform) => ControlEndpoint
}

const CONTROL_SOCKET_FILE = "control.sock"
const CONTROL_DIRECTORY_PREFIX = "ocf-pty-"
const TEMP_DIRECTORY_SUFFIX_LENGTH = 6
// Keep well below the smallest common Unix sun_path limit (103 bytes on
// macOS, 107 bytes on Linux, including the terminating NUL).
const MAX_CONTROL_SOCKET_PATH_BYTES = 100

/**
 * Select short fallback temp roots for a platform. POSIX systems provide the
 * standard `/tmp` and `/var/tmp` directories; Windows uses its system temp
 * directory instead of POSIX-only paths that do not exist on that platform.
 */
export function fallbackControlRoots(platform: NodeJS.Platform, systemRoot: string | undefined): readonly string[] {
    if (platform === "win32") return [join(systemRoot ?? "C:\\Windows", "Temp")]
    return ["/tmp", "/var/tmp"]
}

const SUPERVISOR_ENTRY = pathToFileURL(resolve(dirname(fileURLToPath(import.meta.url)), "pty-supervisor.ts")).href
const SUPERVISOR_BOOTSTRAP = [
    `const module = await import(${JSON.stringify(SUPERVISOR_ENTRY)})`,
    "module.runSupervisorFromEnv(process.env, module.createNodeSupervisorRuntime({",
    "exit: (code) => process.exit(code),",
    "}))",
].join("\n")

const SIGNAL_NUMBERS = osConstants.signals as Record<string, number>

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

/**
 * Create a private control socket directory whose full socket path stays under
 * the platform limit, falling back to short system temp roots when the
 * configured temp directory is too long. Failed or oversized directories are
 * removed before trying the next candidate.
 */
export function createControlSocketDirectory(options: ControlDirectoryOptions = {}): ControlSocketDirectory {
    const roots = options.roots ?? [tmpdir(), ...fallbackControlRoots(process.platform, process.env.SystemRoot)]
    const createTempDirectory = options.createTempDirectory ?? ((prefix) => mkdtempSync(prefix))
    const removeDirectory =
        options.removeDirectory ?? ((directory) => rmSync(directory, { recursive: true, force: true }))
    let lastError: unknown
    for (const root of roots) {
        const prefix = join(root, CONTROL_DIRECTORY_PREFIX)
        const projectedSocketPath = join(`${prefix}${"X".repeat(TEMP_DIRECTORY_SUFFIX_LENGTH)}`, CONTROL_SOCKET_FILE)
        if (Buffer.byteLength(projectedSocketPath) > MAX_CONTROL_SOCKET_PATH_BYTES) continue
        let directory: string
        try {
            directory = createTempDirectory(prefix)
        } catch (error) {
            lastError = error
            continue
        }
        const socketPath = join(directory, CONTROL_SOCKET_FILE)
        if (Buffer.byteLength(socketPath) > MAX_CONTROL_SOCKET_PATH_BYTES) {
            removeDirectory(directory)
            continue
        }
        return { directory, socketPath }
    }
    throw new Error("unable to create a PTY control socket within the platform path limit", { cause: lastError })
}

/** Create the per-spawn supervisor control endpoint for a platform. */
export function createControlEndpoint(platform: NodeJS.Platform): ControlEndpoint {
    if (platform === "win32") {
        return {
            socketPath: `\\\\.\\pipe\\oc-fleet-pty-${randomUUID()}`,
            cleanup() {},
        }
    }
    const { directory, socketPath } = createControlSocketDirectory()
    return {
        socketPath,
        cleanup() {
            rmSync(directory, { recursive: true, force: true })
        },
    }
}

export function terminalExitFromStatus(status: SupervisorExitStatus): TerminalExit {
    if (status.signal === null) return { exitCode: status.code ?? 1 }
    return { exitCode: status.code ?? 0, signal: SIGNAL_NUMBERS[status.signal] }
}

export function createTerminalProcess(
    child: NodePtyChild,
    termination: TerminalTermination,
    exitPort?: TerminalExitPort,
): TerminalProcess {
    let exited = false
    let childExited = false
    let disconnected = false
    let pendingChildExit: TerminalExit | undefined
    let reportedStatus: TerminalExit | undefined
    const exitListeners = new Set<(event: TerminalExit) => void>()
    const emitExit = (event: TerminalExit) => {
        if (exited) return
        exited = true
        for (const listener of [...exitListeners]) listener(event)
    }
    const statusUnsubscribe = exitPort?.onExit((status) => {
        // Record the target status immediately so later termination requests
        // are suppressed, but wait for the PTY child to exit before reporting
        // terminal completion so node-pty can drain trailing output.
        reportedStatus = terminalExitFromStatus(status)
        if (childExited) emitExit(reportedStatus)
    })
    const disconnectUnsubscribe = exitPort?.onDisconnect(() => {
        disconnected = true
        if (reportedStatus !== undefined) return
        if (pendingChildExit !== undefined) emitExit(pendingChildExit)
    })
    const exitSubscription = child.onExit((event) => {
        childExited = true
        if (exitPort === undefined) {
            emitExit(event)
            return
        }
        if (reportedStatus !== undefined) {
            emitExit(reportedStatus)
            return
        }
        pendingChildExit = event
        if (disconnected || !exitPort.isConnected()) emitExit(event)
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
            if (exited || reportedStatus !== undefined) return
            termination.terminate(mode)
        },
        dispose() {
            exitSubscription.dispose()
            statusUnsubscribe?.()
            disconnectUnsubscribe?.()
            termination.dispose()
            exitListeners.clear()
        },
    }
}

export function createSpawnTerminalProcess(deps: SpawnTerminalProcessDeps): SpawnTerminalProcess {
    const createEndpoint = deps.createEndpoint ?? createControlEndpoint
    return async (options) => {
        const endpoint = createEndpoint(deps.platform)
        let channel: SupervisorChannel
        try {
            channel = await deps.createChannel(endpoint.socketPath)
        } catch (error) {
            endpoint.cleanup()
            throw error
        }
        const config: SupervisorConfig = {
            command: options.command,
            args: [...options.args],
            cwd: options.cwd,
            socketPath: endpoint.socketPath,
        }
        const spawnOptions = nodePtySpawnOptions(options, deps.platform)
        spawnOptions.env[SUPERVISOR_CONFIG_ENV] = JSON.stringify(config)
        let child: NodePtyChild
        try {
            child = deps.spawnPty(process.execPath, ["--input-type=module", "-e", SUPERVISOR_BOOTSTRAP], spawnOptions)
        } catch (error) {
            channel.dispose()
            endpoint.cleanup()
            throw error
        }
        return createTerminalProcess(
            child,
            {
                terminate(mode) {
                    channel.terminate(mode)
                },
                dispose() {
                    channel.dispose()
                    endpoint.cleanup()
                },
            },
            channel,
        )
    }
}

export const spawnNodePtyProcess: SpawnTerminalProcess = createSpawnTerminalProcess({
    platform: process.platform,
    spawnPty: (command, args, options) => pty.spawn(command, [...args], options),
    createChannel: createSupervisorChannel,
})
