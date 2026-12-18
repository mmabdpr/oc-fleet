import { afterEach, describe, expect, it } from "vitest"
import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { createControlEndpoint } from "./harness/pty.ts"
import {
    SUPERVISOR_CONFIG_ENV,
    connectSupervisorControl,
    createNodeSupervisorRuntime,
    createSupervisedChildAdapter,
    createSupervisorChannel,
    runSupervisor,
    runSupervisorFromEnv,
    spawnSupervisedChild,
    type SpawnedChildProcess,
    type SupervisedChild,
    type SupervisorConfig,
    type SupervisorConnection,
    type SupervisorControl,
    type SupervisorExitStatus,
    type SupervisorHost,
    type SupervisorRuntime,
    type SupervisorServer,
    type SupervisorServerFactory,
} from "./harness/pty-supervisor.ts"
import { connectSocketPeer, startSocketPeerServer } from "./fixtures/socket-peer.ts"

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
    const dataListeners = new Set<(chunk: string) => void>()
    let destroyCount = 0
    const connection: SupervisorConnection = {
        write(data) {
            writes.push(data)
        },
        onData(listener) {
            dataListeners.add(listener)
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
        emitData(chunk: string) {
            for (const listener of [...dataListeners]) listener(chunk)
        },
        emitError(error: Error) {
            for (const listener of [...errorListeners]) listener(error)
        },
        emitClose() {
            for (const listener of [...closeListeners]) listener()
        },
    }
}

function createFakeServer(options: { listenError?: Error } = {}) {
    const listened: string[] = []
    let handler: ((connection: SupervisorConnection) => void) | undefined
    let closeCount = 0
    let listening = false
    const factory: SupervisorServerFactory = (onConnection) => {
        handler = onConnection
        const server: SupervisorServer = {
            listen(socketPath) {
                listened.push(socketPath)
                if (options.listenError !== undefined) return Promise.reject(options.listenError)
                listening = true
                return Promise.resolve()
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
            if (!listening) throw new Error("control server is not listening")
            if (handler === undefined) throw new Error("control server was not created")
            handler(connection)
        },
    }
}

function createFakeControl() {
    const dataListeners = new Set<(chunk: string) => void>()
    const closeListeners = new Set<() => void>()
    const sent: string[] = []
    const pendingWrites: (() => void)[] = []
    let closeCount = 0
    const control: SupervisorControl = {
        onData(listener) {
            dataListeners.add(listener)
        },
        onClose(listener) {
            closeListeners.add(listener)
        },
        send(data, onSent) {
            sent.push(data)
            pendingWrites.push(onSent)
        },
        close() {
            closeCount += 1
        },
    }
    return {
        control,
        sent,
        closeCount: () => closeCount,
        completeWrite() {
            const onSent = pendingWrites.shift()
            if (onSent === undefined) throw new Error("no pending control write")
            onSent()
        },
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
    }
    return { runtime, control, child, connected, spawned, exits }
}

function createFakeSpawnedProcess() {
    const kills: NodeJS.Signals[] = []
    const exitListeners = new Set<(code: number | null, signal: NodeJS.Signals | null) => void>()
    const errorListeners = new Set<(error: Error) => void>()
    let killResult = true
    const process: SpawnedChildProcess = {
        kill(signal) {
            kills.push(signal)
            return killResult
        },
        onExit(listener) {
            exitListeners.add(listener)
        },
        onError(listener) {
            errorListeners.add(listener)
        },
    }
    return {
        process,
        kills,
        setKillResult(value: boolean) {
            killResult = value
        },
        emitExit(code: number | null, signal: NodeJS.Signals | null) {
            for (const listener of [...exitListeners]) listener(code, signal)
        },
        emitError(error: Error) {
            for (const listener of [...errorListeners]) listener(error)
        },
    }
}

function waitForChildExit(child: SupervisedChild): Promise<{ code: number | null; signal: NodeJS.Signals | null }> {
    return new Promise((resolve) => {
        child.onExit((code, signal) => resolve({ code, signal }))
    })
}

describe("control socket peer fixture (contract tests)", () => {
    it("delivers data from the connected client to the server peer", async () => {
        // Arrange
        const server = await startSocketPeerServer()
        cleanups.push(() => server.close())
        const accepted = server.accept()
        const client = await connectSocketPeer(server.socketPath)
        cleanups.push(() => client.close())
        const connection = await accepted
        const received = connection.nextData()

        // Act
        client.send("ping")

        // Assert
        await expect(received).resolves.toBe("ping")
    })

    it("delivers data from the server peer to the connected client", async () => {
        // Arrange
        const server = await startSocketPeerServer()
        cleanups.push(() => server.close())
        const accepted = server.accept()
        const client = await connectSocketPeer(server.socketPath)
        cleanups.push(() => client.close())
        const connection = await accepted
        const received = client.nextData()

        // Act
        connection.send("pong")

        // Assert
        await expect(received).resolves.toBe("pong")
    })

    it("rejects a client connection when no server is listening", async () => {
        // Arrange
        const endpoint = createControlEndpoint(process.platform)
        cleanups.push(() => endpoint.cleanup())

        // Act
        const connecting = connectSocketPeer(endpoint.socketPath)

        // Assert
        await expect(connecting).rejects.toBeInstanceOf(Error)
    })

    it("rejects starting a peer server on an occupied endpoint and cleans up its endpoint", async () => {
        // Arrange
        const endpoint = createControlEndpoint(process.platform)
        const occupying = await startSocketPeerServer(endpoint)
        cleanups.push(() => occupying.close())
        let cleanupCount = 0
        const secondEndpoint = {
            socketPath: endpoint.socketPath,
            cleanup: () => {
                cleanupCount += 1
            },
        }

        // Act
        const starting = startSocketPeerServer(secondEndpoint)

        // Assert
        await expect(starting).rejects.toThrow(/EADDRINUSE|EACCES/)
        expect(cleanupCount).toBe(1)
    })
})

describe("supervisor control channel (collaboration tests)", () => {
    it("binds the control server to the requested socket path", async () => {
        // Arrange
        const server = createFakeServer()

        // Act
        await createSupervisorChannel("control.sock", server.factory)

        // Assert
        expect(server.listened).toEqual(["control.sock"])
    })

    it("rejects channel creation when the control server fails to bind", async () => {
        // Arrange
        const server = createFakeServer({ listenError: new Error("bind failed") })

        // Act
        const creating = createSupervisorChannel("control.sock", server.factory)

        // Assert
        await expect(creating).rejects.toThrow("bind failed")
        expect(server.closeCount()).toBe(1)
    })

    it("writes a graceful termination command to a connected supervisor", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.terminate("graceful")

        // Assert
        expect(connection.writes).toEqual(["g"])
    })

    it("writes a forced termination command to a connected supervisor", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.terminate("force")

        // Assert
        expect(connection.writes).toEqual(["f"])
    })

    it("queues a termination request until the supervisor connects", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        channel.terminate("graceful")

        // Act
        server.accept(connection.connection)

        // Assert
        expect(connection.writes).toEqual(["g"])
    })

    it("ignores a supervisor connection error", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        cleanups.push(() => channel.dispose())
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        let error: unknown = undefined
        try {
            connection.emitError(new Error("socket error"))
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeUndefined()
        expect(channel.isConnected()).toBe(true)
    })

    it("queues a termination request after the supervisor connection closes", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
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

    it("destroys the active connection and closes the server on dispose", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)

        // Act
        channel.dispose()

        // Assert
        expect(connection.destroyCount()).toBe(1)
        expect(server.closeCount()).toBe(1)
    })

    it("closes the server when disposed before any supervisor connects", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)

        // Act
        channel.dispose()

        // Assert
        expect(server.closeCount()).toBe(1)
    })

    it("ignores a repeated dispose call", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        channel.dispose()

        // Act
        channel.dispose()

        // Assert
        expect(connection.destroyCount()).toBe(1)
        expect(server.closeCount()).toBe(1)
    })

    it("marks the channel connected when the supervisor connects", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()

        // Act
        server.accept(connection.connection)

        // Assert
        expect(channel.isConnected()).toBe(true)
    })

    it("notifies listeners when the supervisor connection closes", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        const events: string[] = []
        channel.onDisconnect(() => events.push("disconnected"))

        // Act
        connection.emitClose()

        // Assert
        expect(events).toEqual(["disconnected"])
        expect(channel.isConnected()).toBe(false)
    })

    it("reports a supervisor exit status to subscribed listeners", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        const statuses: SupervisorExitStatus[] = []
        channel.onExit((status) => statuses.push(status))

        // Act
        connection.emitData('{"code":42,"signal":null}\n')

        // Assert
        expect(statuses).toEqual([{ code: 42, signal: null }])
    })

    it("assembles a supervisor exit status split across chunks", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        const statuses: SupervisorExitStatus[] = []
        channel.onExit((status) => statuses.push(status))
        connection.emitData('{"code":nu')

        // Act
        connection.emitData('ll,"signal":"SIGPIPE"}\n')

        // Assert
        expect(statuses).toEqual([{ code: null, signal: "SIGPIPE" }])
    })

    it("ignores a malformed supervisor status line", async () => {
        // Arrange
        const server = createFakeServer()
        const channel = await createSupervisorChannel("control.sock", server.factory)
        const connection = createFakeConnection()
        server.accept(connection.connection)
        const statuses: SupervisorExitStatus[] = []
        channel.onExit((status) => statuses.push(status))

        // Act
        connection.emitData("not-json\n")

        // Assert
        expect(statuses).toEqual([])
    })
})

describe("supervisor control channel (true external-boundary integration tests)", () => {
    it("delivers termination commands over a real control socket", async () => {
        // Arrange
        const endpoint = createControlEndpoint(process.platform)
        cleanups.push(() => endpoint.cleanup())
        const channel = await createSupervisorChannel(endpoint.socketPath)
        cleanups.push(() => channel.dispose())
        const client = await connectSocketPeer(endpoint.socketPath)
        cleanups.push(() => client.close())
        const received = client.nextData()

        // Act
        channel.terminate("graceful")

        // Assert
        await expect(received).resolves.toBe("g")
    })

    it("rejects channel creation when the control endpoint is already bound", async () => {
        // Arrange
        const endpoint = createControlEndpoint(process.platform)
        const occupying = await startSocketPeerServer(endpoint)
        cleanups.push(() => occupying.close())

        // Act
        const creating = createSupervisorChannel(endpoint.socketPath)

        // Assert
        await expect(creating).rejects.toThrow(/EADDRINUSE|EACCES/)
    })
})

describe("supervisor control client (true external-boundary integration tests)", () => {
    it("delivers control commands as strings from a real supervisor connection", async () => {
        // Arrange
        const server = await startSocketPeerServer()
        cleanups.push(() => server.close())
        const accepted = server.accept()
        const control = connectSupervisorControl(server.socketPath)
        cleanups.push(() => control.close())
        const received = new Promise<string>((resolve) => control.onData(resolve))
        const connection = await accepted

        // Act
        connection.send("g")

        // Assert
        await expect(received).resolves.toBe("g")
    })

    it("sends control data to the harness server and reports when flushed", async () => {
        // Arrange
        const server = await startSocketPeerServer()
        cleanups.push(() => server.close())
        const accepted = server.accept()
        const control = connectSupervisorControl(server.socketPath)
        cleanups.push(() => control.close())
        const connection = await accepted
        const received = connection.nextData()
        let resolveFlush!: () => void
        const flushed = new Promise<void>((resolve) => {
            resolveFlush = resolve
        })

        // Act
        control.send("payload", resolveFlush)

        // Assert
        await expect(received).resolves.toBe("payload")
        await expect(flushed).resolves.toBeUndefined()
    })

    it("notifies when the control socket closes", async () => {
        // Arrange
        const server = await startSocketPeerServer()
        cleanups.push(() => server.close())
        const accepted = server.accept()
        const control = connectSupervisorControl(server.socketPath)
        const closed = new Promise<void>((resolve) => control.onClose(resolve))
        await accepted

        // Act
        control.close()

        // Assert
        await expect(closed).resolves.toBeUndefined()
    })

    it("swallows the socket error when no supervisor is listening", async () => {
        // Arrange
        const endpoint = createControlEndpoint(process.platform)
        cleanups.push(() => endpoint.cleanup())

        // Act
        const supervisor = connectSupervisorControl(endpoint.socketPath)

        // Assert
        const closed = new Promise<void>((resolve) => supervisor.onClose(resolve))
        await expect(closed).resolves.toBeUndefined()
    })
})

describe("supervised child adapter (collaboration tests)", () => {
    it("delegates termination to the spawned process handle", () => {
        // Arrange
        const fake = createFakeSpawnedProcess()
        const child = createSupervisedChildAdapter(fake.process)

        // Act
        const signaled = child.kill("SIGTERM")

        // Assert
        expect(signaled).toBe(true)
        expect(fake.kills).toEqual(["SIGTERM"])
    })

    it("forwards a false termination result from the spawned process handle", () => {
        // Arrange
        const fake = createFakeSpawnedProcess()
        fake.setKillResult(false)
        const child = createSupervisedChildAdapter(fake.process)

        // Act
        const signaled = child.kill("SIGKILL")

        // Assert
        expect(signaled).toBe(false)
    })

    it("delivers the spawned child exit status", () => {
        // Arrange
        const fake = createFakeSpawnedProcess()
        const child = createSupervisedChildAdapter(fake.process)
        const events: { code: number | null; signal: NodeJS.Signals | null }[] = []
        child.onExit((code, signal) => events.push({ code, signal }))

        // Act
        fake.emitExit(7, null)

        // Assert
        expect(events).toEqual([{ code: 7, signal: null }])
    })

    it("maps a spawn error to a deterministic exit status", () => {
        // Arrange
        const fake = createFakeSpawnedProcess()
        const child = createSupervisedChildAdapter(fake.process)
        const events: { code: number | null; signal: NodeJS.Signals | null }[] = []
        child.onExit((code, signal) => events.push({ code, signal }))

        // Act
        fake.emitError(new Error("spawn failed"))

        // Assert
        expect(events).toEqual([{ code: 1, signal: null }])
    })

    it("ignores a spawn error after the child exit was reported", () => {
        // Arrange
        const fake = createFakeSpawnedProcess()
        const child = createSupervisedChildAdapter(fake.process)
        const events: { code: number | null; signal: NodeJS.Signals | null }[] = []
        child.onExit((code, signal) => events.push({ code, signal }))
        fake.emitExit(0, null)

        // Act
        fake.emitError(new Error("late spawn error"))

        // Assert
        expect(events).toEqual([{ code: 0, signal: null }])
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

    it("maps a spawn failure to a deterministic exit status", async () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-supervised-"))
        cleanups.push(() => rmSync(directory, { recursive: true, force: true }))

        // Act
        const child = spawnSupervisedChild({
            command: "oc-fleet-command-that-does-not-exist",
            args: [],
            cwd: process.cwd(),
            socketPath: join(directory, "unused.sock"),
        })

        // Assert
        const event = await waitForChildExit(child)
        expect(event).toEqual({ code: 1, signal: null })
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
        const host: SupervisorHost = { exit: () => {} }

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
        }
        const runtime = createNodeSupervisorRuntime(host)

        // Act
        runtime.exit(7)

        // Assert
        expect(exits).toEqual([7])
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

    it("sends the child exit status and leaves the control channel open until the write completes", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(7, null)

        // Assert
        expect(setup.control.sent).toEqual(['{"code":7,"signal":null}\n'])
        expect(setup.control.closeCount()).toBe(0)
        expect(setup.exits).toEqual([])
    })

    it("closes the control channel and exits the supervisor when the status write completes", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)
        setup.child.emitExit(7, null)

        // Act
        setup.control.completeWrite()

        // Assert
        expect(setup.control.closeCount()).toBe(1)
        expect(setup.exits).toEqual([7])
    })

    it("sends a null exit status when the child reports neither code nor signal", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(null, null)

        // Assert
        expect(setup.control.sent).toEqual(['{"code":null,"signal":null}\n'])
        expect(setup.control.closeCount()).toBe(0)
        expect(setup.exits).toEqual([])
    })

    it("exits with status 1 when the child reports neither code nor signal and the write completes", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)
        setup.child.emitExit(null, null)

        // Act
        setup.control.completeWrite()

        // Assert
        expect(setup.control.closeCount()).toBe(1)
        expect(setup.exits).toEqual([1])
    })

    it("reports the child's terminating signal over the control channel", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)

        // Act
        setup.child.emitExit(null, "SIGPIPE")

        // Assert
        expect(setup.control.sent).toEqual(['{"code":null,"signal":"SIGPIPE"}\n'])
        expect(setup.control.closeCount()).toBe(0)
        expect(setup.exits).toEqual([])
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
        setup.control.emitData("ff")

        // Assert
        expect(setup.child.kills).toEqual(["SIGKILL"])
        expect(setup.control.sent).toEqual(['{"code":0,"signal":null}\n'])
    })

    it("ignores control commands after the child exits", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)
        setup.child.emitExit(0, null)

        // Act
        setup.control.emitData("g")

        // Assert
        expect(setup.child.kills).toEqual([])
    })

    it("does not signal the child when the control channel closes after exit", () => {
        // Arrange
        const setup = createFakeSupervisor()
        runSupervisor(createConfig(), setup.runtime)
        setup.child.emitExit(0, null)

        // Act
        setup.control.emitClose()

        // Assert
        expect(setup.child.kills).toEqual([])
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
