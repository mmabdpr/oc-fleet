import { afterEach, describe, expect, it } from "vitest"
import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs"
import net from "node:net"
import { tmpdir } from "node:os"
import { join } from "node:path"
import {
    SUPERVISOR_CONFIG_ENV,
    connectSupervisorControl,
    createNodeSupervisorRuntime,
    createSupervisorChannel,
    runSupervisor,
    runSupervisorFromEnv,
    spawnSupervisedChild,
    type SupervisorConfig,
    type SupervisorConnection,
    type SupervisorControl,
    type SupervisorHost,
    type SupervisorRuntime,
    type SupervisorServer,
    type SupervisorServerFactory,
    type SupervisedChild,
} from "./harness/pty-supervisor.ts"

// Collaboration tests for the POSIX supervisor control channel and process
// wrapper, plus true external-boundary integration tests for the real Node
// child process, socket, and environment adapters.

const WAIT_TIMEOUT_MS = 5000
const POLL_INTERVAL_MS = 10

function delay(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms))
}

const cleanups: (() => Promise<void> | void)[] = []

afterEach(async () => {
    while (cleanups.length > 0) await cleanups.pop()!()
})

let socketCounter = 0

function createControlSocketPath() {
    if (process.platform === "win32") {
        const name = `oc-fleet-pty-test-${process.pid}-${socketCounter++}`
        return { socketPath: `\\\\.\\pipe\\${name}`, cleanup: () => {} }
    }
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-pty-test-"))
    return {
        socketPath: join(directory, "control.sock"),
        cleanup: () => rmSync(directory, { recursive: true, force: true }),
    }
}

async function connectControlClient(socketPath: string): Promise<net.Socket> {
    const deadline = Date.now() + WAIT_TIMEOUT_MS
    for (;;) {
        try {
            return await new Promise<net.Socket>((resolve, reject) => {
                const socket = net.createConnection(socketPath)
                const onError = (error: Error) => {
                    socket.destroy()
                    reject(error)
                }
                socket.once("error", onError)
                socket.once("connect", () => {
                    socket.off("error", onError)
                    resolve(socket)
                })
            })
        } catch (error) {
            if (Date.now() >= deadline) throw error
            await delay(POLL_INTERVAL_MS)
        }
    }
}

async function startControlServer() {
    const control = createControlSocketPath()
    cleanups.push(control.cleanup)
    const connections: net.Socket[] = []
    const server = net.createServer((socket) => {
        connections.push(socket)
    })
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject)
        server.listen(control.socketPath, () => resolve())
    })
    cleanups.push(
        () =>
            new Promise<void>((resolve) => {
                for (const socket of connections) socket.destroy()
                server.close(() => resolve())
            }),
    )
    return { socketPath: control.socketPath, connections }
}

async function waitForServerConnection(connections: net.Socket[]): Promise<net.Socket> {
    const deadline = Date.now() + WAIT_TIMEOUT_MS
    while (connections.length === 0) {
        if (Date.now() >= deadline) throw new Error("timed out waiting for a control connection")
        await delay(POLL_INTERVAL_MS)
    }
    return connections[0]
}

async function waitForFile(path: string): Promise<void> {
    const deadline = Date.now() + WAIT_TIMEOUT_MS
    while (!existsSync(path)) {
        if (Date.now() >= deadline) throw new Error(`timed out waiting for ${path}`)
        await delay(POLL_INTERVAL_MS)
    }
}

function createConfig(): SupervisorConfig {
    return {
        command: "env",
        args: ["echo", "hi"],
        cwd: "workspace",
        socketPath: "control.sock",
    }
}

function createFakeConnection() {
    const writes: string[] = []
    const errorListeners = new Set<(error: Error) => void>()
    const closeListeners = new Set<() => void>()
    let destroyCount = 0
    const connection: SupervisorConnection = {
        write(data) {
            writes.push(data)
        },
        onClose(listener) {
            closeListeners.add(listener)
        },
        onError(listener) {
            errorListeners.add(listener)
        },
        destroy() {
            destroyCount += 1
        },
    }
    return {
        connection,
        writes,
        destroyCount: () => destroyCount,
        emitError(error: Error) {
            for (const listener of [...errorListeners]) listener(error)
        },
        emitClose() {
            for (const listener of [...closeListeners]) listener()
        },
    }
}

function createFakeServer() {
    const listened: string[] = []
    let handler: ((connection: SupervisorConnection) => void) | undefined
    let closeCount = 0
    const factory: SupervisorServerFactory = (onConnection) => {
        handler = onConnection
        const server: SupervisorServer = {
            listen(socketPath) {
                listened.push(socketPath)
            },
            close() {
                closeCount += 1
            },
        }
        return server
    }
    return {
        factory,
        listened,
        closeCount: () => closeCount,
        accept(connection: SupervisorConnection) {
            if (handler === undefined) throw new Error("control server was not created")
            handler(connection)
        },
    }
}

function createFakeControl() {
    const dataListeners = new Set<(chunk: string) => void>()
    const closeListeners = new Set<() => void>()
    let closeCount = 0
    const control: SupervisorControl = {
        onData(listener) {
            dataListeners.add(listener)
        },
        onClose(listener) {
            closeListeners.add(listener)
        },
        close() {
            closeCount += 1
        },
    }
    return {
        control,
        closeCount: () => closeCount,
        emitData(chunk: string) {
            for (const listener of [...dataListeners]) listener(chunk)
        },
        emitClose() {
            for (const listener of [...closeListeners]) listener()
        },
    }
}

function createFakeChild() {
    const kills: NodeJS.Signals[] = []
    const exitListeners = new Set<(code: number | null, signal: NodeJS.Signals | null) => void>()
    let onKill: ((signal: NodeJS.Signals) => boolean) | undefined
    const child: SupervisedChild = {
        kill(signal) {
            kills.push(signal)
            return onKill ? onKill(signal) : true
        },
        onExit(listener) {
            exitListeners.add(listener)
        },
    }
    return {
        child,
        kills,
        setOnKill(handler: (signal: NodeJS.Signals) => boolean) {
            onKill = handler
        },
        emitExit(code: number | null, signal: NodeJS.Signals | null) {
            for (const listener of [...exitListeners]) listener(code, signal)
        },
    }
}

function createFakeSupervisor() {
    const control = createFakeControl()
    const child = createFakeChild()
    const connected: string[] = []
    const spawned: SupervisorConfig[] = []
    const exits: number[] = []
    const raised: NodeJS.Signals[] = []
    const runtime: SupervisorRuntime = {
        connect(socketPath) {
            connected.push(socketPath)
            return control.control
        },
        spawnChild(config) {
            spawned.push(config)
            return child.child
        },
        exit(code) {
            exits.push(code)
        },
        raise(signal) {
            raised.push(signal)
        },
    }
    return { runtime, control, child, connected, spawned, exits, raised }
}

function waitForChildExit(child: SupervisedChild): Promise<{ code: number | null; signal: NodeJS.Signals | null }> {
    return new Promise((resolve) => {
        child.onExit((code, signal) => resolve({ code, signal }))
    })
}

describe("supervisor control channel (collaboration tests)", () => {
    it("writes a graceful termination command to a connected supervisor", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.terminate("graceful")

        // Assert
        expect(connection.writes).toEqual(["g"])
        expect(server.listened).toEqual(["control.sock"])
    })

    it("writes a forced termination command to a connected supervisor", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.terminate("force")

        // Assert
        expect(connection.writes).toEqual(["f"])
    })

    it("queues a termination request until the supervisor connects", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        channel.terminate("graceful")

        // Act
        server.accept(connection.connection)

        // Assert
        expect(connection.writes).toEqual(["g"])
    })

    it("ignores a supervisor connection error", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        cleanups.push(() => channel.dispose())
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        const emitError = () => connection.emitError(new Error("socket error"))

        // Assert
        expect(emitError).not.toThrow()
    })

    it("queues a termination request after the supervisor connection closes", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const first = createFakeConnection()
        const second = createFakeConnection()
        server.accept(first.connection)
        first.emitClose()
        channel.terminate("force")

        // Act
        server.accept(second.connection)

        // Assert
        expect(first.writes).toEqual([])
        expect(second.writes).toEqual(["f"])
    })

    it("destroys the active connection and closes the server on dispose", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.dispose()

        // Assert
        expect(connection.destroyCount()).toBe(1)
        expect(server.closeCount()).toBe(1)
    })

    it("closes the server when disposed before any supervisor connects", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)

        // Act
        channel.dispose()

        // Assert
        expect(server.closeCount()).toBe(1)
    })

    it("ignores a repeated dispose call", () => {
        // Arrange
        const server = createFakeServer()
        const channel = createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        channel.dispose()

        // Act
        channel.dispose()

        // Assert
        expect(connection.destroyCount()).toBe(1)
        expect(server.closeCount()).toBe(1)
    })

    it("delivers termination commands over a real control socket", async () => {
        // Arrange
        const control = createControlSocketPath()
        cleanups.push(control.cleanup)
        const channel = createSupervisorChannel(control.socketPath)
        cleanups.push(() => channel.dispose())
        const client = await connectControlClient(control.socketPath)
        cleanups.push(() => {
            client.destroy()
        })
        const received = new Promise<string>((resolve) => {
            client.setEncoding("utf8")
            client.once("data", resolve)
        })

        // Act
        channel.terminate("graceful")

        // Assert
        await expect(received).resolves.toBe("g")
    })
})

describe("supervisor control client (true external-boundary integration tests)", () => {
    it("delivers control commands as strings from a real supervisor connection", async () => {
        // Arrange
        const server = await startControlServer()
        const control = connectSupervisorControl(server.socketPath)
        cleanups.push(() => control.close())
        const received = new Promise<string>((resolve) => control.onData(resolve))
        const connection = await waitForServerConnection(server.connections)

        // Act
        connection.write("g")

        // Assert
        await expect(received).resolves.toBe("g")
    })

    it("notifies when the control socket closes", async () => {
        // Arrange
        const server = await startControlServer()
        const control = connectSupervisorControl(server.socketPath)
        const closed = new Promise<void>((resolve) => control.onClose(resolve))
        await waitForServerConnection(server.connections)

        // Act
        control.close()

        // Assert
        await expect(closed).resolves.toBeUndefined()
    })

    it("swallows the socket error when no supervisor is listening", async () => {
        // Arrange
        const control = createControlSocketPath()
        cleanups.push(control.cleanup)

        // Act
        const supervisor = connectSupervisorControl(control.socketPath)

        // Assert
        const closed = new Promise<void>((resolve) => supervisor.onClose(resolve))
        await expect(closed).resolves.toBeUndefined()
    })
})

describe("supervised child adapter (true external-boundary integration tests)", () => {
    it("removes the supervisor configuration from the child environment", async () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-supervised-"))
        cleanups.push(() => rmSync(directory, { recursive: true, force: true }))
        const marker = join(directory, "env.txt")
        const previous = process.env[SUPERVISOR_CONFIG_ENV]
        process.env[SUPERVISOR_CONFIG_ENV] = "supervisor-secret"
        cleanups.push(() => {
            if (previous === undefined) delete process.env[SUPERVISOR_CONFIG_ENV]
            else process.env[SUPERVISOR_CONFIG_ENV] = previous
        })
        const script = `require("node:fs").writeFileSync(${JSON.stringify(marker)}, String(process.env[${JSON.stringify(SUPERVISOR_CONFIG_ENV)}]))`
        const config: SupervisorConfig = {
            command: process.execPath,
            args: ["-e", script],
            cwd: process.cwd(),
            socketPath: join(directory, "unused.sock"),
        }

        // Act
        const child = spawnSupervisedChild(config)

        // Assert
        const event = await waitForChildExit(child)
        expect(event.code).toBe(0)
        expect(readFileSync(marker, "utf8")).toBe("undefined")
    })

    it("forwards a termination signal to a running supervised child", async () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-supervised-"))
        cleanups.push(() => rmSync(directory, { recursive: true, force: true }))
        const ready = join(directory, "ready")
        const script = [
            'const fs = require("node:fs")',
            `fs.writeFileSync(${JSON.stringify(ready)}, "ready")`,
            "setInterval(() => {}, 1000)",
        ].join("; ")
        const child = spawnSupervisedChild({
            command: process.execPath,
            args: ["-e", script],
            cwd: process.cwd(),
            socketPath: join(directory, "unused.sock"),
        })
        let exited = false
        const exit = new Promise<{ code: number | null; signal: NodeJS.Signals | null }>((resolve) => {
            child.onExit((code, signal) => {
                exited = true
                resolve({ code, signal })
            })
        })
        cleanups.push(() => {
            if (!exited) child.kill("SIGKILL")
        })
        await waitForFile(ready)

        // Act
        const signaled = child.kill("SIGKILL")

        // Assert
        expect(signaled).toBe(true)
        const event = await exit
        if (process.platform !== "win32") {
            expect(event.signal).toBe("SIGKILL")
        }
    })

    it("returns false when the supervised child has already exited", async () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-supervised-"))
        cleanups.push(() => rmSync(directory, { recursive: true, force: true }))
        const child = spawnSupervisedChild({
            command: process.execPath,
            args: ["-e", "process.exit(0)"],
            cwd: process.cwd(),
            socketPath: join(directory, "unused.sock"),
        })
        await waitForChildExit(child)

        // Act
        const signaled = child.kill("SIGKILL")

        // Assert
        expect(signaled).toBe(false)
    })
})

describe("node supervisor runtime wiring (collaboration tests)", () => {
    it("wires the node runtime to the supervisor adapters", () => {
        // Arrange
        const host: SupervisorHost = { exit: () => {}, killSelf: () => {} }

        // Act
        const runtime = createNodeSupervisorRuntime(host)

        // Assert
        expect(runtime.spawnChild).toBe(spawnSupervisedChild)
        expect(runtime.connect).toBe(connectSupervisorControl)
    })

    it("delegates runtime exit to the host", () => {
        // Arrange
        const exits: number[] = []
        const host: SupervisorHost = {
            exit: (code) => exits.push(code),
            killSelf: () => {},
        }
        const runtime = createNodeSupervisorRuntime(host)

        // Act
        runtime.exit(7)

        // Assert
        expect(exits).toEqual([7])
    })

    it("delegates runtime signal re-raise to the host", () => {
        // Arrange
        const signals: NodeJS.Signals[] = []
        const host: SupervisorHost = {
            exit: () => {},
            killSelf: (signal) => signals.push(signal),
        }
        const runtime = createNodeSupervisorRuntime(host)

        // Act
        runtime.raise("SIGTERM")

        // Assert
        expect(signals).toEqual(["SIGTERM"])
    })
})

describe("supervisor process loop (collaboration tests)", () => {
    it("connects to the control socket and spawns the configured child", () => {
        // Arrange
        const setup = createFakeSupervisor()
        const config = createConfig()

        // Act
        runSupervisor(config, setup.runtime)

        // Assert
        expect(setup.connected).toEqual(["control.sock"])
        expect(setup.spawned).toEqual([config])
    })

    it.each([
        ["g", "SIGTERM"],
        ["f", "SIGKILL"],
    ] as const)("forwards the %s control command as %s", (command, expected) => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.control.emitData(command)

        // Assert
        expect(setup.child.kills).toEqual([expected])
    })

    it("ignores unknown control commands", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.control.emitData("x")

        // Assert
        expect(setup.child.kills).toEqual([])
    })

    it("forwards every control command in a chunk", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.control.emitData("gf")

        // Assert
        expect(setup.child.kills).toEqual(["SIGTERM", "SIGKILL"])
    })

    it("kills the child when the control channel closes", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.control.emitClose()

        // Assert
        expect(setup.child.kills).toEqual(["SIGKILL"])
    })

    it("mirrors the child exit code and closes the control channel", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(7, null)

        // Assert
        expect(setup.exits).toEqual([7])
        expect(setup.raised).toEqual([])
        expect(setup.control.closeCount()).toBe(1)
    })

    it("exits with status 1 when the child reports neither code nor signal", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(null, null)

        // Assert
        expect(setup.exits).toEqual([1])
        expect(setup.raised).toEqual([])
    })

    it("re-raises the child's terminating signal", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(null, "SIGTERM")

        // Assert
        expect(setup.raised).toEqual(["SIGTERM"])
        expect(setup.exits).toEqual([])
        expect(setup.control.closeCount()).toBe(1)
    })

    it("does not signal again when the child exits during signal delivery", () => {
        // Arrange
        const setup = createFakeSupervisor()
        setup.child.setOnKill(() => {
            setup.child.emitExit(0, null)
            return false
        })
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.control.emitData("f")

        // Assert
        expect(setup.child.kills).toEqual(["SIGKILL"])
        expect(setup.exits).toEqual([0])
        expect(setup.raised).toEqual([])
        expect(setup.control.closeCount()).toBe(1)
    })

    it("runs the supervisor with configuration read from the environment", () => {
        // Arrange
        const setup = createFakeSupervisor()
        const config = createConfig()
        const env = { [SUPERVISOR_CONFIG_ENV]: JSON.stringify(config) }

        // Act
        runSupervisorFromEnv(env, setup.runtime)

        // Assert
        expect(setup.connected).toEqual(["control.sock"])
        expect(setup.spawned).toEqual([config])
    })
})
