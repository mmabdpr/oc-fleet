import { spawn } from "node:child_process"
import net from "node:net"
import type { TerminalKillMode } from "./pty.ts"

export const SUPERVISOR_CONFIG_ENV = "OC_FLEET_PTY_SUPERVISOR"

export type SupervisorConfig = {
    command: string
    args: readonly string[]
    cwd: string
    socketPath: string
}

export type SupervisorExitStatus = {
    code: number | null
    signal: NodeJS.Signals | null
}

export type SupervisorChannel = {
    terminate(mode: TerminalKillMode): void
    onExit(listener: (status: SupervisorExitStatus) => void): () => void
    onDisconnect(listener: () => void): () => void
    isConnected(): boolean
    dispose(): void
}

export type SupervisorConnection = {
    write(data: string): void
    onData(listener: (chunk: string) => void): void
    onClose(listener: () => void): void
    onError(listener: (error: Error) => void): void
    destroy(): void
}

export type SupervisorServer = {
    listen(socketPath: string): Promise<void>
    close(): void
}

export type SupervisorServerFactory = (onConnection: (connection: SupervisorConnection) => void) => SupervisorServer

export type SupervisorControl = {
    onData(listener: (chunk: string) => void): void
    onClose(listener: () => void): void
    send(data: string, onSent: () => void): void
    close(): void
}

export type SupervisedChild = {
    kill(signal: NodeJS.Signals): boolean
    onExit(listener: (code: number | null, signal: NodeJS.Signals | null) => void): void
}

export type SupervisorRuntime = {
    spawnChild(config: SupervisorConfig): SupervisedChild
    connect(socketPath: string): SupervisorControl
    exit(code: number): void
}

export type SupervisorHost = {
    exit(code: number): void
}

export type SpawnedChildProcess = {
    kill(signal: NodeJS.Signals): boolean
    onExit(listener: (code: number | null, signal: NodeJS.Signals | null) => void): void
    onError(listener: (error: Error) => void): void
}

export function parseSupervisorConfig(raw: string | undefined): SupervisorConfig {
    if (raw === undefined) throw new Error("missing PTY supervisor configuration")
    return JSON.parse(raw) as SupervisorConfig
}

export function supervisorConfigFromEnv(env: Readonly<Record<string, string | undefined>>): SupervisorConfig {
    return parseSupervisorConfig(env[SUPERVISOR_CONFIG_ENV])
}

export function encodeSupervisorExit(status: SupervisorExitStatus): string {
    return `${JSON.stringify(status)}\n`
}

export function parseSupervisorExit(line: string): SupervisorExitStatus | undefined {
    let parsed: unknown
    try {
        parsed = JSON.parse(line)
    } catch {
        return undefined
    }
    if (typeof parsed !== "object" || parsed === null) return undefined
    const candidate = parsed as { code?: unknown; signal?: unknown }
    const code = candidate.code
    const signal = candidate.signal
    if (code !== null && typeof code !== "number") return undefined
    if (signal !== null && typeof signal !== "string") return undefined
    return { code, signal: signal as NodeJS.Signals | null }
}

/**
 * Map a single-character supervisor control command to the signal the
 * supervisor sends its directly owned child process.
 */
export function killSignalForCommand(command: string): NodeJS.Signals | undefined {
    if (command === "g") return "SIGTERM"
    if (command === "f") return "SIGKILL"
    return undefined
}

function createNetSupervisorServer(onConnection: (connection: SupervisorConnection) => void): SupervisorServer {
    const server = net.createServer((socket) => {
        socket.setEncoding("utf8")
        onConnection({
            write(data) {
                socket.write(data)
            },
            onData(listener) {
                socket.on("data", listener)
            },
            onClose(listener) {
                socket.on("close", listener)
            },
            onError(listener) {
                socket.on("error", listener)
            },
            destroy() {
                socket.destroy()
            },
        })
    })
    return {
        listen(socketPath) {
            return new Promise<void>((resolve, reject) => {
                const onError = (error: Error) => {
                    server.off("listening", onListening)
                    reject(error)
                }
                const onListening = () => {
                    server.off("error", onError)
                    resolve()
                }
                server.once("error", onError)
                server.once("listening", onListening)
                server.listen(socketPath)
            })
        },
        close() {
            server.close()
        },
    }
}

/**
 * Owned control channel from the harness to the per-spawn supervisor process.
 * The Unix-domain socket or Windows named-pipe connection is a stable handle
 * acquired while the supervisor is still owned by the harness: once the
 * supervisor exits, writes fail on the closed connection and can never reach a
 * reused process ID. The supervisor reports the target's real exit status over
 * this channel so signal terminations are preserved independently of the
 * supervisor's own exit status.
 */
export async function createSupervisorChannel(
    socketPath: string,
    createServer: SupervisorServerFactory = createNetSupervisorServer,
): Promise<SupervisorChannel> {
    let connection: SupervisorConnection | undefined
    let disposed = false
    let statusBuffer = ""
    const pending: string[] = []
    const exitListeners = new Set<(status: SupervisorExitStatus) => void>()
    const disconnectListeners = new Set<() => void>()
    const server = createServer((socket) => {
        connection = socket
        socket.onError(() => {})
        socket.onData((chunk) => {
            statusBuffer += chunk
            let newlineIndex = statusBuffer.indexOf("\n")
            while (newlineIndex !== -1) {
                const line = statusBuffer.slice(0, newlineIndex)
                statusBuffer = statusBuffer.slice(newlineIndex + 1)
                const status = parseSupervisorExit(line)
                if (status !== undefined) {
                    for (const listener of [...exitListeners]) listener(status)
                }
                newlineIndex = statusBuffer.indexOf("\n")
            }
        })
        socket.onClose(() => {
            connection = undefined
            for (const listener of [...disconnectListeners]) listener()
        })
        for (const command of pending.splice(0)) socket.write(command)
    })
    try {
        await server.listen(socketPath)
    } catch (error) {
        server.close()
        throw error
    }
    return {
        terminate(mode) {
            const command = mode === "graceful" ? "g" : "f"
            if (connection === undefined) pending.push(command)
            else connection.write(command)
        },
        onExit(listener) {
            exitListeners.add(listener)
            return () => exitListeners.delete(listener)
        },
        onDisconnect(listener) {
            disconnectListeners.add(listener)
            return () => disconnectListeners.delete(listener)
        },
        isConnected() {
            return connection !== undefined
        },
        dispose() {
            if (disposed) return
            disposed = true
            connection?.destroy()
            connection = undefined
            server.close()
        },
    }
}

/**
 * Connect the supervisor to the harness control socket. Connection errors are
 * swallowed so the close notification still stops the supervised child.
 */
export function connectSupervisorControl(socketPath: string): SupervisorControl {
    const socket = net.connect(socketPath)
    socket.setEncoding("utf8")
    socket.on("error", () => {})
    return {
        onData(listener) {
            socket.on("data", listener)
        },
        onClose(listener) {
            socket.on("close", () => listener())
        },
        send(data, onSent) {
            socket.write(data, () => onSent())
        },
        close() {
            socket.destroy()
        },
    }
}

/**
 * Wrap a spawned child process handle as the owned termination port. Node's
 * child handle is acquired at spawn and libuv serializes reaping with the
 * event loop, so `kill` cannot signal a reused PID. Spawn failures are mapped
 * to a deterministic exit status so the supervisor always reports a result.
 */
export function createSupervisedChildAdapter(process: SpawnedChildProcess): SupervisedChild {
    return {
        kill(signal) {
            return process.kill(signal)
        },
        onExit(listener) {
            let settled = false
            const finish = (code: number | null, signal: NodeJS.Signals | null) => {
                if (settled) return
                settled = true
                listener(code, signal)
            }
            process.onExit((code, signal) => finish(code, signal))
            process.onError(() => finish(1, null))
        },
    }
}

/**
 * Spawn the supervised target with inherited standard streams so it stays
 * attached to the pseudoterminal, and wrap the Node child handle as the owned
 * termination port.
 */
export function spawnSupervisedChild(config: SupervisorConfig): SupervisedChild {
    const env = { ...process.env }
    delete env[SUPERVISOR_CONFIG_ENV]
    const child = spawn(config.command, [...config.args], {
        cwd: config.cwd,
        env,
        stdio: "inherit",
    })
    return createSupervisedChildAdapter({
        kill(signal) {
            return child.kill(signal)
        },
        onExit(listener) {
            child.once("exit", listener)
        },
        onError(listener) {
            child.once("error", listener)
        },
    })
}

export function createNodeSupervisorRuntime(host: SupervisorHost): SupervisorRuntime {
    return {
        spawnChild: spawnSupervisedChild,
        connect: connectSupervisorControl,
        exit: host.exit,
    }
}

export function runSupervisor(config: SupervisorConfig, runtime: SupervisorRuntime): void {
    const control = runtime.connect(config.socketPath)
    const child = runtime.spawnChild(config)
    let childExited = false
    control.onData((chunk) => {
        if (childExited) return
        for (const command of chunk) {
            if (childExited) break
            const signal = killSignalForCommand(command)
            if (signal !== undefined) child.kill(signal)
        }
    })
    control.onClose(() => {
        if (!childExited) child.kill("SIGKILL")
    })
    child.onExit((code, signal) => {
        childExited = true
        control.send(encodeSupervisorExit({ code, signal }), () => {
            control.close()
            runtime.exit(code ?? 1)
        })
    })
}

export function runSupervisorFromEnv(
    env: Readonly<Record<string, string | undefined>>,
    runtime: SupervisorRuntime,
): void {
    runSupervisor(supervisorConfigFromEnv(env), runtime)
}
