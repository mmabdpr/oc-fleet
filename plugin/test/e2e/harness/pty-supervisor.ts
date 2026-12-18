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

export type SupervisorChannel = {
    terminate(mode: TerminalKillMode): void
    dispose(): void
}

export type SupervisorConnection = {
    write(data: string): void
    onClose(listener: () => void): void
    onError(listener: (error: Error) => void): void
    destroy(): void
}

export type SupervisorServer = {
    listen(socketPath: string): void
    close(): void
}

export type SupervisorServerFactory = (onConnection: (connection: SupervisorConnection) => void) => SupervisorServer

export type SupervisorControl = {
    onData(listener: (chunk: string) => void): void
    onClose(listener: () => void): void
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
    raise(signal: NodeJS.Signals): void
}

export type SupervisorHost = {
    exit(code: number): void
    killSelf(signal: NodeJS.Signals): void
}

export function parseSupervisorConfig(raw: string | undefined): SupervisorConfig {
    if (raw === undefined) throw new Error("missing PTY supervisor configuration")
    return JSON.parse(raw) as SupervisorConfig
}

export function supervisorConfigFromEnv(env: Readonly<Record<string, string | undefined>>): SupervisorConfig {
    return parseSupervisorConfig(env[SUPERVISOR_CONFIG_ENV])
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
        onConnection({
            write(data) {
                socket.write(data)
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
            server.listen(socketPath)
        },
        close() {
            server.close()
        },
    }
}

/**
 * Owned control channel from the harness to the per-spawn supervisor process.
 * The Unix-domain socket connection is a stable handle acquired while the
 * supervisor is still owned by the harness: once the supervisor exits, writes
 * fail on the closed socket and can never reach a reused process ID.
 */
export function createSupervisorChannel(
    socketPath: string,
    createServer: SupervisorServerFactory = createNetSupervisorServer,
): SupervisorChannel {
    let connection: SupervisorConnection | undefined
    let disposed = false
    const pending: string[] = []
    const server = createServer((socket) => {
        connection = socket
        socket.onError(() => {})
        socket.onClose(() => {
            connection = undefined
        })
        for (const command of pending.splice(0)) socket.write(command)
    })
    server.listen(socketPath)
    return {
        terminate(mode) {
            const command = mode === "graceful" ? "g" : "f"
            if (connection === undefined) pending.push(command)
            else connection.write(command)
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
        close() {
            socket.destroy()
        },
    }
}

/**
 * Spawn the supervised target with inherited standard streams so it stays
 * attached to the pseudoterminal, and wrap the Node child handle as the owned
 * termination port. Node's child handle is acquired at spawn and libuv
 * serializes reaping with the event loop, so `kill` cannot signal a reused PID.
 */
export function spawnSupervisedChild(config: SupervisorConfig): SupervisedChild {
    const env = { ...process.env }
    delete env[SUPERVISOR_CONFIG_ENV]
    const child = spawn(config.command, [...config.args], {
        cwd: config.cwd,
        env,
        stdio: "inherit",
    })
    return {
        kill(signal) {
            return child.kill(signal)
        },
        onExit(listener) {
            child.once("exit", listener)
        },
    }
}

export function createNodeSupervisorRuntime(host: SupervisorHost): SupervisorRuntime {
    return {
        spawnChild: spawnSupervisedChild,
        connect: connectSupervisorControl,
        exit: host.exit,
        raise: host.killSelf,
    }
}

export function runSupervisor(config: SupervisorConfig, runtime: SupervisorRuntime): void {
    const control = runtime.connect(config.socketPath)
    const child = runtime.spawnChild(config)
    control.onData((chunk) => {
        for (const command of chunk) {
            const signal = killSignalForCommand(command)
            if (signal !== undefined) child.kill(signal)
        }
    })
    control.onClose(() => {
        child.kill("SIGKILL")
    })
    child.onExit((code, signal) => {
        control.close()
        if (signal !== null) runtime.raise(signal)
        else runtime.exit(code ?? 1)
    })
}

export function runSupervisorFromEnv(
    env: Readonly<Record<string, string | undefined>>,
    runtime: SupervisorRuntime,
): void {
    runSupervisor(supervisorConfigFromEnv(env), runtime)
}
