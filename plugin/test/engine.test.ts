// State-based unit tests for the engine process adapter. The process, clock,
// and environment fakes implement the owned ports; cases assert request
// framing, bounded deadlines, restart state, and stdout handling.
import assert from "node:assert/strict"
import { EventEmitter } from "node:events"
import { join } from "node:path"
import test from "node:test"
import {
    ENGINE_LONG_TIMEOUT_MS,
    ENGINE_PROTOCOL,
    ENGINE_READ_TIMEOUT_MS,
    ENGINE_VERSION,
    EngineClient,
    EngineTimeoutError,
    engineBuildId,
    engineFor,
    classifyEngineError,
    describeEngineFailure,
    isReadMethod,
    isUnknownMethod,
    resolveEngine,
    type EngineCommand,
    type EngineLogSink,
    type EnginePing,
    type EngineStat,
} from "../src/engine.ts"
import { sessionRef } from "../src/loop-session.ts"
import { nodeFilesystem } from "../src/ports.ts"
import type { EngineEnvironment, EnginePorts, EngineProcess, EngineSpawnOptions } from "../src/ports.ts"
import { defineEnginePortContracts } from "./contracts/engine-ports.ts"

const FAKE_ENGINE: EngineCommand = { command: "fake-engine", args: ["--fake"], label: "fake-engine" }

class FakeStream extends EventEmitter {
    encoding: string | null = null

    setEncoding(encoding: string): this {
        this.encoding = encoding
        return this
    }
}

type WriteMode = "ok" | "defer" | "error" | "throw"

type FakeChildOptions = {
    writable?: boolean
    writeMode?: WriteMode
    writeError?: Error
    throwValue?: unknown
}

class FakeChild extends EventEmitter implements EngineProcess {
    pid = 4242
    killed = false
    readonly writes: string[] = []
    readonly killSignals: Array<string | undefined> = []
    readonly stdout = new FakeStream()
    readonly stderr = new FakeStream()
    readonly stdin: { writable: boolean; write: (data: string, callback?: (error?: Error | null) => void) => boolean }
    private readonly writeMode: WriteMode
    private readonly writeError?: Error
    private readonly throwValue?: unknown
    private readonly deferred: Array<(error?: Error | null) => void> = []

    constructor(options: FakeChildOptions = {}) {
        super()
        this.writeMode = options.writeMode ?? "ok"
        this.writeError = options.writeError
        this.throwValue = options.throwValue
        this.stdin = {
            writable: options.writable ?? true,
            write: (data, callback) => this.onWrite(data, callback),
        }
    }

    deliverWriteError(error: Error): void {
        for (const callback of this.deferred.splice(0)) {
            callback(error)
        }
    }

    kill(signal?: string | number): boolean {
        this.killSignals.push(typeof signal === "string" ? signal : undefined)
        this.killed = true
        return true
    }

    private onWrite(data: string, callback?: (error?: Error | null) => void): boolean {
        this.writes.push(data)
        if (this.writeMode === "throw") {
            throw this.throwValue
        }
        if (this.writeMode === "error") {
            callback?.(this.writeError ?? new Error("write failed"))
            return true
        }
        if (this.writeMode === "defer") {
            if (callback) {
                this.deferred.push(callback)
            }
            return true
        }
        callback?.(null)
        return true
    }
}

type SpawnCall = {
    command: string
    args: readonly string[]
    options: {
        cwd?: string
        env?: NodeJS.ProcessEnv
        stdio?: unknown
    }
}

type SpawnFunction = (command: string, args: readonly string[], options: EngineSpawnOptions) => EngineProcess

function fakeSpawn(children: FakeChild[]) {
    const calls: SpawnCall[] = []
    let next = 0
    const spawnProcess: SpawnFunction = (command, args, options) => {
        calls.push({ command, args, options })
        const child = children[next]
        next += 1
        if (!child) {
            throw new Error("fake spawn received no child")
        }
        return child
    }
    return { spawn: spawnProcess, calls }
}

type FakeEnvironmentOptions = {
    variables?: Record<string, string | undefined>
    home?: string
    moduleDirectory?: string
    exists?: (path: string) => boolean
    statMtime?: EngineStat
}

/** In-memory environment port for collaboration tests. */
function fakeEnvironment(options: FakeEnvironmentOptions = {}): EngineEnvironment {
    const variables = options.variables ?? {}
    return {
        variable: (name) => variables[name],
        variables: (overrides) => ({ ...variables, ...overrides }),
        home: () => options.home ?? "/home/tester",
        join: (...segments) => join(...segments),
        moduleDirectory: () => options.moduleDirectory ?? "/repo/plugin/src",
        exists: options.exists ?? (() => false),
        statMtime: options.statMtime ?? (() => null),
    }
}

/** Full engine-port fixture for collaboration tests. */
function testPorts(overrides: Partial<EnginePorts> = {}): EnginePorts {
    return {
        spawn: () => {
            throw new Error("unexpected engine spawn")
        },
        clock: { now: () => 1_000 },
        environment: fakeEnvironment(),
        filesystem: nodeFilesystem,
        ...overrides,
    }
}

type MakeClientOptions = {
    root?: string
    children?: FakeChild[]
    logging?: boolean
    pluginLog?: EngineLogSink
    dotnet?: string
    engine?: EngineCommand | null
    statMtime?: EngineStat
    requestTimeoutMs?: number
    readTimeoutMs?: number
    longTimeoutMs?: number
    idleStopMs?: number
    ports?: Partial<EnginePorts>
    readRetryDelaysMs?: readonly number[]
    readRetryBudgetMs?: number
    sleep?: (ms: number) => Promise<void>
}

function makeClient(options: MakeClientOptions = {}) {
    const root = options.root ?? "/tmp/oc-fleet-engine-test"
    const children = options.children ?? [new FakeChild()]
    const spawner = fakeSpawn(children)
    const ports = testPorts({ spawn: spawner.spawn, ...options.ports })
    const environment = ports.environment
    const client = new EngineClient(root, {
        dotnet: options.dotnet,
        logging: options.logging ?? false,
        pluginLog: options.pluginLog,
        ports,
        engineCommand: () => (options.engine === undefined ? FAKE_ENGINE : options.engine),
        statMtime: options.statMtime,
        requestTimeoutMs: options.requestTimeoutMs,
        readTimeoutMs: options.readTimeoutMs,
        longTimeoutMs: options.longTimeoutMs,
        idleStopMs: options.idleStopMs ?? 600_000,
        // Retries are off unless a case opts in, so deadline cases see one attempt.
        readRetryDelaysMs: options.readRetryDelaysMs ?? [],
        readRetryBudgetMs: options.readRetryBudgetMs,
        sleep: options.sleep,
    })
    return { client, children, spawner, root, environment, ports }
}

async function waitFor(predicate: () => boolean, label = "condition"): Promise<void> {
    for (let attempt = 0; attempt < 100; attempt += 1) {
        if (predicate()) {
            return
        }
        await new Promise<void>((resolve) => setImmediate(resolve))
    }
    throw new Error(`timed out waiting for ${label}`)
}

function respond(child: FakeChild, response: Record<string, unknown>): void {
    child.stdout.emit("data", `${JSON.stringify(response)}\n`)
}

function pingInfo(overrides: Partial<EnginePing> = {}): EnginePing {
    return {
        ok: true,
        root: "/tmp/project",
        initialized: true,
        version: ENGINE_VERSION,
        protocol: ENGINE_PROTOCOL,
        ...overrides,
    }
}

type MutableMtime = { mtimeMs: number }

/** Arrange a client holding a pinged child whose engine target can be rebuilt in place. */
async function arrangeRestartableClient(mtime: MutableMtime) {
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({
        children: [first, second],
        statMtime: () => ({ mtimeMs: mtime.mtimeMs }),
    })
    const initial = client.ping()
    await waitFor(() => first.writes.length === 1, "initial ping write")
    respond(first, { id: "req-1", result: pingInfo() })
    await initial
    return { client, spawner, first, second }
}

function stubPingClient(responses: Array<EnginePing | Error | string>) {
    const client = new EngineClient("/tmp/project", {
        logging: false,
        engineCommand: () => FAKE_ENGINE,
        statMtime: () => null,
        ports: testPorts({ clock: { now: () => 0 }, environment: fakeEnvironment() }),
    })
    let stops = 0
    let pings = 0

    client.stop = () => {
        stops += 1
    }
    client.ping = async () => {
        const response = responses[Math.min(pings, responses.length - 1)]
        pings += 1
        if (response instanceof Error || typeof response === "string") {
            throw response
        }
        return response
    }

    return { client, stops: () => stops, pings: () => pings }
}

test("engineFor stops legacy registries and reuses only a matching engine", () => {
    const registry = globalThis as typeof globalThis & {
        __ocFleetEngine?: EngineClient
        __ocFleetEngines?: Map<string, EngineClient>
    }
    const legacy = new EngineClient("/legacy", { logging: false, ports: testPorts() })
    const legacyStops: Array<string | undefined> = []
    legacy.stop = (reason) => {
        legacyStops.push(reason)
    }
    registry.__ocFleetEngines = new Map([["/legacy", legacy]])
    delete registry.__ocFleetEngine

    try {
        const created = engineFor("/first", { ports: testPorts() })
        assert.equal(registry.__ocFleetEngines, undefined)
        assert.deepEqual(legacyStops, [undefined])
        assert.equal(registry.__ocFleetEngine, created)
        assert.equal(created.clientProtocol, ENGINE_PROTOCOL)
        assert.equal(created.clientVersion, ENGINE_VERSION)

        assert.equal(engineFor("/second", { ports: testPorts() }), created)

        const incompatible = new EngineClient("/incompatible", { logging: false, ports: testPorts() })
        Object.defineProperty(incompatible, "clientProtocol", { value: ENGINE_PROTOCOL - 1 })
        const incompatibleStops: Array<string | undefined> = []
        incompatible.stop = (reason) => {
            incompatibleStops.push(reason)
        }
        registry.__ocFleetEngine = incompatible

        const replacement = engineFor("/third", { ports: testPorts() })
        assert.notEqual(replacement, incompatible)
        assert.deepEqual(incompatibleStops, ["replaced"])
        assert.equal(registry.__ocFleetEngine, replacement)
    } finally {
        delete registry.__ocFleetEngine
        delete registry.__ocFleetEngines
    }
})

// Test kind: collaboration test between engineFor and the PluginLog sink port.
test("engineFor attaches a log sink to an existing matching engine", async () => {
    // Arrange
    const registry = globalThis as typeof globalThis & { __ocFleetEngine?: EngineClient }
    const root = "/attached-engine"
    const child = new FakeChild()
    const spawner = fakeSpawn([child])
    const ports = testPorts({ spawn: spawner.spawn })
    const engineCommand = () => FAKE_ENGINE
    const existing = engineFor(root, { ports, engineCommand })
    const events: Array<{ origin: string; record: unknown; root: string }> = []
    const pluginLog: EngineLogSink = {
        enqueue: (origin, record, eventRoot) => {
            events.push({ origin, record, root: eventRoot })
            return true
        },
    }
    try {
        // Act
        const reused = engineFor(root, { ports, engineCommand, pluginLog })
        const result = reused.ensure()
        await waitFor(() => child.writes.length === 1, "request write")
        respond(child, { id: "req-1", result: pingInfo() })
        await result

        // Assert
        assert.equal(reused, existing)
        assert.deepEqual(
            events.map((entry) => ({
                origin: entry.origin,
                event: (entry.record as { event?: string }).event,
                action: (entry.record as { attrs?: { action?: string } }).attrs?.action,
            })),
            [
                { origin: "plugin", event: "plugin.engine.lifecycle", action: "spawn" },
                { origin: "plugin", event: "plugin.engine.lifecycle", action: "ready" },
            ],
        )
    } finally {
        delete registry.__ocFleetEngine
    }
})

test("resolveEngine turns the OC_FLEET_ENGINE dll into a dotnet command", () => {
    // Arrange
    const dll = "/opt/oc-fleet/oc-fleet-engine.dll"
    const environment = fakeEnvironment({
        variables: { OC_FLEET_ENGINE: dll },
        exists: (path) => path === dll,
    })

    // Act
    const command = resolveEngine({ environment })

    // Assert
    assert.deepEqual(command, {
        command: "dotnet",
        args: [dll],
        label: dll,
    })
})

test("resolveEngine uses OC_FLEET_DOTNET for a dll target", () => {
    // Arrange
    const dll = "/opt/oc-fleet/oc-fleet-engine.dll"
    const environment = fakeEnvironment({
        variables: { OC_FLEET_ENGINE: dll, OC_FLEET_DOTNET: "/opt/dotnet" },
        exists: () => true,
    })

    // Act
    const command = resolveEngine({ environment })

    // Assert
    assert.deepEqual(command, {
        command: "/opt/dotnet",
        args: [dll],
        label: dll,
    })
})

test("resolveEngine returns an executable target unchanged", () => {
    // Arrange
    const executable = "/opt/oc-fleet/oc-fleet-engine"
    const environment = fakeEnvironment({
        variables: { OC_FLEET_ENGINE: executable },
        exists: () => true,
    })

    // Act
    const command = resolveEngine({ environment })

    // Assert
    assert.deepEqual(command, {
        command: executable,
        args: [],
        label: executable,
    })
})

test("resolveEngine returns null after checking the repo and home candidates", () => {
    // Arrange
    const home = "/home/tester"
    const checked: string[] = []
    const environment = fakeEnvironment({
        variables: {},
        home,
        exists: (path) => {
            checked.push(path)
            return false
        },
    })

    // Act
    const command = resolveEngine({ environment })

    // Assert
    assert.equal(command, null)
    assert.equal(checked.length, 3)
    assert.ok(checked[0].endsWith(join("src", "OcFleet.Engine", "bin", "Release", "net11.0", "oc-fleet-engine.dll")))
    assert.ok(checked[1].endsWith(join("artifacts", "engine", "oc-fleet-engine.dll")))
    assert.ok(checked[2].endsWith(join(".local", "share", "oc-fleet", "engine", "oc-fleet-engine.dll")))
})

test("resolveEngine falls back to the home candidate", () => {
    // Arrange
    const home = "/home/tester"
    const homeDll = join(home, ".local", "share", "oc-fleet", "engine", "oc-fleet-engine.dll")
    const environment = fakeEnvironment({
        variables: {},
        home,
        exists: (path) => path === homeDll,
    })

    // Act
    const command = resolveEngine({ environment })

    // Assert
    assert.deepEqual(command, {
        command: "dotnet",
        args: [homeDll],
        label: homeDll,
    })
})

test("call writes JSON-RPC requests, resolves replies, and reuses the child", async () => {
    const { client, children, spawner } = makeClient({ root: "/tmp/oc-fleet-root" })
    const child = children[0]

    const first = client.call<{ ok: boolean }>("ping", { nested: { depth: 1 } }, "/tmp/override-root")
    await waitFor(() => child.writes.length === 1, "first request write")

    assert.equal(child.stdout.encoding, "utf8")
    assert.equal(child.stderr.encoding, "utf8")
    assert.deepEqual(JSON.parse(child.writes[0]), {
        id: "req-1",
        method: "ping",
        params: { nested: { depth: 1 }, root: "/tmp/override-root" },
    })
    assert.equal(spawner.calls.length, 1)
    assert.equal(spawner.calls[0].command, FAKE_ENGINE.command)
    assert.deepEqual(spawner.calls[0].args, FAKE_ENGINE.args)
    assert.equal(spawner.calls[0].options.cwd, "/home/tester")
    assert.equal(spawner.calls[0].options.env?.DOTNET_NOLOGO, "1")
    assert.equal(spawner.calls[0].options.env?.DOTNET_CLI_TELEMETRY_OPTOUT, "1")

    respond(child, { id: "req-1", result: { ok: true } })
    assert.deepEqual(await first, { ok: true })

    const second = client.ping()
    await waitFor(() => child.writes.length === 2, "second request write")
    respond(child, { id: "req-2", result: pingInfo() })
    assert.deepEqual(await second, pingInfo())
    assert.equal(spawner.calls.length, 1)

    client.stop()
})

test("call spawns a fresh child when the tracked one was killed", async () => {
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    const result = client.call("ping")
    await waitFor(() => first.writes.length === 1, "first request write")
    respond(first, { id: "req-1", result: "one" })
    assert.equal(await result, "one")

    first.killed = true
    const retried = client.call("ping")
    await waitFor(() => second.writes.length === 1, "second request write")
    assert.equal(spawner.calls.length, 2)
    respond(second, { id: "req-2", result: "two" })
    assert.equal(await retried, "two")

    client.stop()
})

test("call rejects engine error responses with and without a code", async () => {
    const { client, children } = makeClient()
    const child = children[0]

    const coded = client.call("first")
    await waitFor(() => child.writes.length === 1, "first request write")
    respond(child, { id: "req-1", error: { message: "boom", code: "invalid_params" } })
    await assert.rejects(coded, (error: Error & { code?: string }) => {
        assert.equal(error.message, "boom")
        assert.equal(error.code, "invalid_params")
        return true
    })

    const uncoded = client.call("second")
    await waitFor(() => child.writes.length === 2, "second request write")
    respond(child, { id: "req-2", error: { message: "plain failure" } })
    await assert.rejects(uncoded, (error: Error & { code?: string }) => {
        assert.equal(error.message, "plain failure")
        assert.equal(error.code, undefined)
        return true
    })

    client.stop()
})

test("call retries once after an unknown-method error", async () => {
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    const result = client.call("brand_new_method")
    await waitFor(() => first.writes.length === 1, "first request write")
    respond(first, { id: "req-1", error: { message: "unknown method: brand_new_method" } })

    await waitFor(() => second.writes.length === 1, "retry request write")
    assert.equal(first.killSignals.length, 1)
    assert.equal(spawner.calls.length, 2)
    respond(second, { id: "req-2", result: "retried" })
    assert.equal(await result, "retried")

    client.stop()
})

test("call retries an unknown-method error reported by code", async () => {
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    const result = client.call("another_new_method")
    await waitFor(() => first.writes.length === 1, "first request write")
    respond(first, { id: "req-1", error: { message: "bad method", code: "unknown_method" } })

    await waitFor(() => second.writes.length === 1, "retry request write")
    assert.equal(spawner.calls.length, 2)
    respond(second, { id: "req-2", result: "ok" })
    assert.equal(await result, "ok")

    client.stop()
})

test("call does not retry unrelated engine errors", async () => {
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    const result = client.call("method")
    await waitFor(() => first.writes.length === 1, "request write")
    respond(first, { id: "req-1", error: { message: "bad request", code: "invalid_params" } })

    await assert.rejects(result, /bad request/)
    assert.equal(spawner.calls.length, 1)
    client.stop()
})

test("isUnknownMethod classifies codes, messages, and non-objects", () => {
    assert.equal(isUnknownMethod(null), false)
    assert.equal(isUnknownMethod("unknown method"), false)
    assert.equal(isUnknownMethod(new Error("unknown method: x")), true)
    assert.equal(isUnknownMethod({ code: "unknown_method" }), true)
    assert.equal(isUnknownMethod({ message: "unknown method: x" }), true)
    assert.equal(isUnknownMethod({ code: "other", message: "nope" }), false)
    assert.equal(isUnknownMethod({ code: "other", message: 42 }), false)
    assert.equal(isUnknownMethod({}), false)
})

test("call times out, restarts a stuck engine, and ignores a late write callback", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild({ writeMode: "defer" })
    const { client } = makeClient({ children: [child], requestTimeoutMs: 25, idleStopMs: 1_000_000 })
    const result = client.call("slow")
    await waitFor(() => child.writes.length === 1, "request write")

    // Act
    t.mock.timers.tick(25)
    const rejection = await result.then(
        () => undefined,
        (error: unknown) => error,
    )

    const killSignalsAtTimeout = [...child.killSignals]
    child.deliverWriteError(new Error("late failure"))

    // Assert
    assert.match((rejection as Error).message, /oc-fleet engine timed out on slow/)
    assert.deepEqual(killSignalsAtTimeout, ["SIGTERM"])
    assert.deepEqual(child.killSignals, ["SIGTERM"])
    client.stop()
})

test("call applies the short read deadline to ordinary methods", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const first = new FakeChild()
    const { client } = makeClient({
        children: [first],
        readTimeoutMs: 2_000,
        idleStopMs: 1_000_000,
    })
    const stalled = client.call("board_tasks")
    await waitFor(() => first.writes.length === 1, "board request write")

    // Act
    t.mock.timers.tick(2_000)

    // Assert
    await assert.rejects(stalled, (error: unknown) => {
        assert.ok(error instanceof EngineTimeoutError)
        assert.equal(error.code, "engine_timeout")
        assert.equal(error.method, "board_tasks")
        assert.equal(error.timeoutMs, 2_000)
        assert.match(error.message, /oc-fleet engine timed out on board_tasks after 2s/)
        return true
    })
    assert.deepEqual(first.killSignals, ["SIGTERM"])
    client.stop()
})

test("a timed-out read respawns the engine on the next call", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({
        children: [first, second],
        readTimeoutMs: 2_000,
        idleStopMs: 1_000_000,
    })
    const stalled = client.call("board_tasks")
    await waitFor(() => first.writes.length === 1, "board request write")
    t.mock.timers.tick(2_000)
    const firstFailure = await stalled.then(
        () => undefined,
        (error: unknown) => error,
    )

    // Act
    const retried = client.call("status")
    await waitFor(() => second.writes.length === 1, "retry request write")
    respond(second, { id: "req-2", result: { ok: true } })

    // Assert
    assert.ok(firstFailure instanceof Error)
    assert.match(firstFailure.message, /oc-fleet engine timed out on board_tasks/)
    assert.deepEqual(await retried, { ok: true })
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

test("call gives long-running methods their own bounded deadline", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 50,
        longTimeoutMs: 500,
        idleStopMs: 1_000_000,
    })
    const long = client.call("quota")
    await waitFor(() => child.writes.length === 1, "quota request write")

    // Act
    t.mock.timers.tick(500)

    // Assert
    await assert.rejects(long, /oc-fleet engine timed out on quota after 500ms/)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
    client.stop()
})

test("file-backed mutations use the long deadline instead of the read deadline", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 50,
        longTimeoutMs: 500,
        idleStopMs: 1_000_000,
    })
    const write = client.call("attach_file")
    await waitFor(() => child.writes.length === 1, "attach_file request write")

    // Act
    t.mock.timers.tick(500)

    // Assert
    await assert.rejects(write, /oc-fleet engine timed out on attach_file after 500ms/)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
    client.stop()
})

test("open_attachment uses the long deadline for large file content", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 50,
        longTimeoutMs: 500,
        idleStopMs: 1_000_000,
    })
    const read = client.call("open_attachment")
    await waitFor(() => child.writes.length === 1, "open_attachment request write")

    // Act
    t.mock.timers.tick(500)

    // Assert
    await assert.rejects(read, /oc-fleet engine timed out on open_attachment after 500ms/)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
    client.stop()
})

test("a timed-out read keeps a pending file write alive instead of killing it", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 50,
        longTimeoutMs: 5_000,
        idleStopMs: 1_000_000,
    })
    const write = client.call("attach_file")
    const read = client.call("board_tasks")
    await waitFor(() => child.writes.length === 2, "file write and read writes")

    // Act
    t.mock.timers.tick(50)
    const rejection = await read.then(
        () => undefined,
        (error: unknown) => error,
    )
    const killSignalsAtTimeout = [...child.killSignals]
    respond(child, { id: "req-1", result: { attached: true } })
    const settled = await write

    // Assert
    assert.match((rejection as Error).message, /oc-fleet engine timed out on board_tasks/)
    assert.deepEqual(killSignalsAtTimeout, [])
    assert.deepEqual(settled, { attached: true })
    client.stop()
})

test("a timed-out read keeps a long request in flight instead of killing it", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 50,
        longTimeoutMs: 5_000,
        idleStopMs: 1_000_000,
    })
    const long = client.call("integrate")
    const read = client.call("board_tasks")
    await waitFor(() => child.writes.length === 2, "long and read writes")

    // Act
    t.mock.timers.tick(50)
    const rejection = await read.then(
        () => undefined,
        (error: unknown) => error,
    )
    const killSignalsAtTimeout = [...child.killSignals]
    respond(child, { id: "req-1", result: { integrated: true } })
    const settled = await long

    // Assert
    assert.match((rejection as Error).message, /oc-fleet engine timed out on board_tasks/)
    assert.deepEqual(killSignalsAtTimeout, [])
    assert.deepEqual(settled, { integrated: true })
    client.stop()
})

test("ensure does not stop an engine that is busy with a long request", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 100,
        longTimeoutMs: 5_000,
        idleStopMs: 1_000_000,
    })
    const long = client.call("integrate")
    await waitFor(() => child.writes.length === 1, "long request write")
    const ensured = client.ensure()
    await waitFor(() => child.writes.length === 2, "ensure ping write")

    // Act
    t.mock.timers.tick(100)
    const failure = await ensured.catch((error: unknown) => error)
    const killSignalsAtFailure = [...child.killSignals]
    respond(child, { id: "req-1", result: { integrated: true } })
    const settled = await long

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /busy with a long request/)
    assert.deepEqual(killSignalsAtFailure, [])
    assert.deepEqual(settled, { integrated: true })
    client.stop()
})

test("ensure defers a version restart while a long request is in flight", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], readTimeoutMs: 100, longTimeoutMs: 5_000 })
    const long = client.call("integrate")
    await waitFor(() => child.writes.length === 1, "long request write")
    const ensured = client.ensure()
    await waitFor(() => child.writes.length === 2, "ensure ping write")

    // Act
    respond(child, { id: "req-2", result: pingInfo({ version: "0.7.0" }) })
    const failure = await ensured.catch((error: unknown) => error)
    const killSignalsAtFailure = [...child.killSignals]
    respond(child, { id: "req-1", result: { integrated: true } })
    const settled = await long

    // Assert
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /busy with a long request/)
    assert.deepEqual(killSignalsAtFailure, [])
    assert.deepEqual(settled, { integrated: true })
    client.stop()
})

test("read and long engine deadlines stay ordered", () => {
    // Arrange
    const readTimeoutMs = ENGINE_READ_TIMEOUT_MS
    const longTimeoutMs = ENGINE_LONG_TIMEOUT_MS

    // Act
    const ordered = readTimeoutMs < longTimeoutMs

    // Assert
    assert.ok(ordered)
})

test("call rejects when the request write fails", async () => {
    const child = new FakeChild({
        writeMode: "error",
        writeError: Object.assign(new Error("broken pipe"), { code: "EPIPE" }),
    })
    const { client } = makeClient({ children: [child] })

    await assert.rejects(client.call("ping"), /broken pipe/)
    client.stop()
})

test("call rethrows synchronous write failures, including non-errors", async () => {
    const child = new FakeChild({ writeMode: "throw", throwValue: "sync failure" })
    const { client } = makeClient({ children: [child] })

    await assert.rejects(client.call("ping"), (reason: unknown) => reason === "sync failure")
    client.stop()
})

test("call surfaces spawn errors and remembers the failure", async () => {
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    child.emit("error", new Error("spawn failed"))
    await assert.rejects(result, /fake-engine: spawn failed/)

    child.stdin.writable = false
    await assert.rejects(client.call("ping"), /fake-engine: spawn failed/)
    client.stop()
})

test("call reports a missing engine process", async () => {
    const child = new FakeChild({ writable: false })
    const { client } = makeClient({ children: [child] })

    await assert.rejects(client.call("ping"), /oc-fleet engine is not running/)
    client.stop()
})

test("call rejects when no engine binary can be found", async () => {
    const { client } = makeClient({ engine: null })

    await assert.rejects(client.call("ping"), /cannot find the oc-fleet engine/)
})

test("child exit rejects pending calls and the next call respawns", async (t) => {
    t.mock.method(console, "error", () => {})
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    const pendingCall = client.call("ping")
    await waitFor(() => first.writes.length === 1, "first request write")
    first.stderr.emit("data", "fatal: no runtime\n")
    first.emit("exit", 3, null)
    await assert.rejects(pendingCall, /oc-fleet engine exited \(3\): fatal: no runtime/)

    const next = client.call("ping")
    await waitFor(() => second.writes.length === 1, "second request write")
    respond(second, { id: "req-2", result: "alive" })
    assert.equal(await next, "alive")
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

test("child exit messages cover signal, zero, and unknown outcomes", async () => {
    const cases: Array<[number | null, string | null, RegExp]> = [
        [null, "SIGKILL", /oc-fleet engine exited \(SIGKILL\)/],
        [0, null, /oc-fleet engine exited \(0\)/],
        [null, null, /oc-fleet engine exited \(unknown\)/],
    ]

    for (const [code, signal, expected] of cases) {
        const child = new FakeChild()
        const { client } = makeClient({ children: [child] })
        const pendingCall = client.call("ping")
        await waitFor(() => child.writes.length === 1, "request write")
        child.emit("exit", code, signal)
        await assert.rejects(pendingCall, expected)
        child.emit("exit", code, signal)
        client.stop()
    }
})

test("stdout parsing ignores blanks, invalid JSON, and unknown ids", async (t) => {
    t.mock.method(console, "error", () => {})
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    child.stdout.emit("data", "\n   \nnot json\n")
    child.stdout.emit("data", '{"id":null,"result":"ignored"}\n{"result":"ignored"}\n')
    child.stdout.emit("data", '{"id":"req-999","result":"ignored"}\n')
    child.stdout.emit("data", '{"id":"req-1","res')
    child.stdout.emit("data", 'ult":"ok"}\n')

    assert.equal(await result, "ok")
    client.stop()
})

test("stderr forwarding scrubs a session id split across chunks into whole lines", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const pending = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")

    try {
        // Act
        child.stderr.emit("data", "warn for ses_split")
        child.stderr.emit("data", "_loop_id failed\nsecond line\n")

        // Assert
        const expected = sessionRef("ses_split_loop_id")
        assert.ok(lines.some((line) => line.includes(`warn for ${expected} failed`)))
        assert.ok(lines.some((line) => line.includes("second line")))
        assert.ok(lines.every((line) => !line.includes("ses_split_loop_id")))
    } finally {
        respond(child, { id: "req-1", result: "ok" })
        await pending.catch(() => undefined)
        client.stop()
    }
})

test("stderr flushing at exit scrubs an unterminated line", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const pending = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    child.stderr.emit("data", "echo ses_unterminated")

    // Act
    child.emit("exit", 3, null)

    // Assert
    const failure = await pending.then(
        () => undefined,
        (reason: unknown) => reason,
    )
    assert.ok(failure instanceof Error)
    assert.match(failure.message, /oc-fleet engine exited \(3\)/)
    assert.ok(lines.some((line) => line.includes(`echo ${sessionRef("ses_unterminated")}`)))
    assert.ok(lines.every((line) => !line.includes("ses_unterminated")))
    client.stop()
})

test("stderr exit detail keeps complete lines so a size cut cannot leave an id fragment", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const pending = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    const longLine = `${"x".repeat(4_100)} tail ses_boundary_fragment`

    // Act
    child.stderr.emit("data", `${longLine}\nfinal line\n`)
    child.emit("exit", 3, null)

    // Assert
    const failure = await pending.then(
        () => undefined,
        (reason: unknown) => reason,
    )
    assert.ok(failure instanceof Error)
    assert.equal(failure.message, "oc-fleet engine exited (3): final line")
    assert.ok(lines.some((line) => line.includes(`tail ${sessionRef("ses_boundary_fragment")}`)))
    assert.ok(lines.every((line) => !line.includes("ses_boundary_fragment")))
    client.stop()
})

test("stderr line cap discards an oversized line instead of cutting a session id", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const pending = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    const token = "ses_straddle_straddle_secret"
    // The 4,104-character line puts the 4,000-character slice boundary just after "ses_".
    const straddling = `${"a".repeat(100)}${token}${"b".repeat(3_976)}`

    try {
        // Act
        child.stderr.emit("data", straddling)
        child.stderr.emit("data", "c")
        child.stderr.emit("data", "\nnext line\n")

        // Assert
        assert.ok(lines.some((line) => line.includes("next line")))
        assert.ok(lines.every((line) => !line.includes(token) && !line.includes("straddle_secret")))
    } finally {
        respond(child, { id: "req-1", result: "ok" })
        await pending.catch(() => undefined)
        client.stop()
    }
})

test("stderr buffering stays per child when a replacement supersedes a running child", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "restart ping write")

    try {
        // Act
        first.stderr.emit("data", "stale ")
        second.stderr.emit("data", "fresh\n")

        // Assert
        assert.ok(lines.some((line) => line.includes("fresh")))
        assert.ok(lines.every((line) => !line.includes("stale")))
    } finally {
        respond(second, { id: "req-3", result: pingInfo() })
        await ensured.catch(() => undefined)
        client.stop()
    }
})

test("stdout non-JSON output scrubs embedded session ids", async (t) => {
    // Arrange
    const lines: string[] = []
    t.mock.method(console, "error", (line: unknown) => {
        lines.push(String(line))
    })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const pending = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")

    try {
        // Act
        child.stdout.emit("data", "not json for ses_stdout_echo\n")

        // Assert
        assert.ok(
            lines.some((line) =>
                line.includes(`ignored non-JSON output: not json for ${sessionRef("ses_stdout_echo")}`),
            ),
        )
        assert.ok(lines.every((line) => !line.includes("ses_stdout_echo")))
    } finally {
        respond(child, { id: "req-1", result: "ok" })
        await pending.catch(() => undefined)
        client.stop()
    }
})

test("stdout resolves multiple pending requests from one chunk", async () => {
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    const first = client.call("one")
    await waitFor(() => child.writes.length === 1, "first request write")
    const second = client.call("two")
    await waitFor(() => child.writes.length === 2, "second request write")

    child.stdout.emit(
        "data",
        `${JSON.stringify({ id: "req-1", result: 1 })}\n${JSON.stringify({ id: "req-2", result: 2 })}\n`,
    )
    assert.equal(await first, 1)
    assert.equal(await second, 2)
    client.stop()
})

test("stop rejects pending calls, kills once, and is idempotent", async () => {
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    const first = client.call("one")
    const second = client.call("two")
    await waitFor(() => child.writes.length === 2, "request writes")

    client.stop("shutdown")
    await assert.rejects(first, /oc-fleet engine stopped/)
    await assert.rejects(second, /oc-fleet engine stopped/)
    assert.deepEqual(child.killSignals, ["SIGTERM"])

    client.stop()
    assert.deepEqual(child.killSignals, ["SIGTERM"])
})

test("stop leaves an already killed child alone", async () => {
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")

    child.killed = true
    client.stop()
    assert.deepEqual(child.killSignals, [])
})

// Collaboration test (R-0003): EngineClient consumes the additive ping
// capability field through its fake engine-process port.
test("ping exposes additive engine capabilities without changing protocol 12", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })

    // Act
    const pending = client.ping()
    await waitFor(() => child.writes.length === 1, "ping write")
    respond(child, {
        id: "req-1",
        result: pingInfo({ capabilities: ["log_ingest"] }),
    })
    const info = await pending

    // Assert
    assert.equal(ENGINE_PROTOCOL, 12)
    assert.equal(info.protocol, 12)
    assert.deepEqual(info.capabilities, ["log_ingest"])
    client.stop()
})

test("idle engine stops after the configured interval", async (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], idleStopMs: 10 })

    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")

    t.mock.timers.tick(10)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
})

test("idle stop reschedules while a request is pending", async (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], idleStopMs: 10, requestTimeoutMs: 1_000_000 })

    const result = client.call("slow")
    await waitFor(() => child.writes.length === 1, "request write")
    t.mock.timers.tick(10)
    assert.deepEqual(child.killSignals, [])

    respond(child, { id: "req-1", result: "done" })
    assert.equal(await result, "done")
    t.mock.timers.tick(10)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
})

// Test kind: collaboration test between EngineClient lifecycle transitions
// and the injected PluginLog port.
test("engine lifecycle events are emitted through the configured log sink", async () => {
    // Arrange
    const child = new FakeChild()
    const events: Array<{ origin: string; record: unknown; root: string }> = []
    const pluginLog: EngineLogSink = {
        enqueue: (origin, record, root) => {
            events.push({ origin, record, root })
            return true
        },
    }
    const { client } = makeClient({ children: [child], logging: true, pluginLog })

    // Act
    const result = client.ensure()
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: pingInfo() })
    await result

    // Assert
    assert.deepEqual(
        events.map((entry) => ({
            origin: entry.origin,
            event: (entry.record as { event?: string }).event,
            action: (entry.record as { attrs?: { action?: string } }).attrs?.action,
        })),
        [
            { origin: "plugin", event: "plugin.engine.lifecycle", action: "spawn" },
            { origin: "plugin", event: "plugin.engine.lifecycle", action: "ready" },
        ],
    )
    assert.ok(events.every((entry) => entry.root === "/tmp/oc-fleet-engine-test"))
})

// Test kind: state-based unit test for the lifecycle logging guard when the
// sink is absent.
test("engine ensure succeeds when logging is enabled without a lifecycle sink", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], logging: true })

    // Act
    const result = client.ensure()
    await waitFor(() => child.writes.length === 1, "ensure request write")
    respond(child, { id: "req-1", result: pingInfo() })
    const ensured = await result

    // Assert
    assert.equal(ensured.ok, true)
})

test("ensure restarts a reported-not-ok engine and surfaces persistent mismatch", async () => {
    const reported = stubPingClient([pingInfo({ ok: false }), pingInfo({ ok: false })])
    await assert.rejects(reported.client.ensure(), /oc-fleet engine reported not ok; rebuild/)
    assert.equal(reported.stops(), 1)
    assert.equal(reported.pings(), 2)

    const recovered = stubPingClient([pingInfo({ ok: false }), pingInfo()])
    const result = await recovered.client.ensure()
    assert.equal(result.ok, true)
    assert.equal(result.restarted, true)
})

test("ensure reports legacy protocol and unknown version mismatches", async () => {
    const legacyProtocol = stubPingClient([
        pingInfo({ protocol: undefined as unknown as number }),
        pingInfo({ protocol: undefined as unknown as number }),
    ])
    await assert.rejects(legacyProtocol.client.ensure(), /protocol mismatch \(expected 12, got legacy\)/)
    assert.equal(legacyProtocol.stops(), 1)

    const unknownVersion = stubPingClient([
        pingInfo({ version: undefined as unknown as string }),
        pingInfo({ version: undefined as unknown as string }),
    ])
    await assert.rejects(unknownVersion.client.ensure(), /version mismatch \(expected 0\.8\.1, got unknown\)/)
})

test("ensure falls back to the requested root and ensureCompatible delegates", async () => {
    const fallback = stubPingClient([pingInfo({ root: "" })])
    const result = await fallback.client.ensure("/tmp/requested")
    assert.equal(result.root, "/tmp/requested")
    assert.equal(result.restarted, false)

    const compatible = stubPingClient([pingInfo()])
    await compatible.client.ensureCompatible()
    assert.equal(compatible.pings(), 1)
})

test("ensure wraps restart failures with the engine error message", async () => {
    const errored = stubPingClient([new Error("missing"), new Error("still down")])
    await assert.rejects(errored.client.ensure(), /not available after restart for \/tmp\/project: still down/)

    const nonError = stubPingClient([new Error("missing"), "still down"])
    await assert.rejects(nonError.client.ensure(), /not available after restart for \/tmp\/project: still down/)
})

test("engineBuildId reports no-engine without a command", () => {
    // Arrange
    const command = null

    // Act
    const buildId = engineBuildId(command, () => null)

    // Assert
    assert.equal(buildId, "no-engine")
})

test("engineBuildId falls back to the target when its mtime is unreadable", () => {
    // Arrange
    const command: EngineCommand = { command: "dotnet", args: ["/tmp/engine.dll"], label: "/tmp/engine.dll" }

    // Act
    const buildId = engineBuildId(command, () => null)

    // Assert
    assert.equal(buildId, "/tmp/engine.dll")
})

test("engineBuildId includes a dll target's modification time", () => {
    // Arrange
    const command: EngineCommand = { command: "dotnet", args: ["/tmp/engine.dll"], label: "/tmp/engine.dll" }

    // Act
    const buildId = engineBuildId(command, () => ({ mtimeMs: 1234 }))

    // Assert
    assert.equal(buildId, "/tmp/engine.dll@1234")
})

test("engineBuildId includes an executable target's modification time", () => {
    // Arrange
    const executable: EngineCommand = { command: "/tmp/engine", args: [], label: "/tmp/engine" }

    // Act
    const buildId = engineBuildId(executable, () => ({ mtimeMs: 5 }))

    // Assert
    assert.equal(buildId, "/tmp/engine@5")
})

test("engineFor replaces a matching engine whose resolved build changed", () => {
    // Arrange
    const registry = globalThis as typeof globalThis & {
        __ocFleetEngine?: EngineClient
    }
    const existing = new EngineClient("/stale", {
        logging: false,
        engineCommand: () => FAKE_ENGINE,
        statMtime: () => ({ mtimeMs: 1 }),
        ports: testPorts(),
    })
    const stops: Array<string | undefined> = []
    existing.stop = (reason) => {
        stops.push(reason)
    }
    registry.__ocFleetEngine = existing

    try {
        // Act
        const replacement = engineFor("/fresh", {
            engineCommand: () => FAKE_ENGINE,
            statMtime: () => ({ mtimeMs: 2 }),
            ports: testPorts(),
        })

        // Assert
        assert.notEqual(replacement, existing)
        assert.deepEqual(stops, ["replaced"])
        assert.equal(registry.__ocFleetEngine, replacement)
    } finally {
        delete registry.__ocFleetEngine
    }
})

test("ensure keeps a running engine whose build predates its spawn", async () => {
    // Arrange
    const first = new FakeChild()
    const { client, spawner } = makeClient({
        children: [first],
        statMtime: () => ({ mtimeMs: 1_000 }),
    })
    const initial = client.ping()
    await waitFor(() => first.writes.length === 1, "initial ping write")
    respond(first, { id: "req-1", result: pingInfo() })
    await initial

    // Act
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    const result = await ensured

    // Assert
    assert.equal(result.restarted, false)
    assert.deepEqual(first.killSignals, [])
    assert.equal(spawner.calls.length, 1)
    client.stop()
})

test("ensure survives the superseded child exiting after the replacement spawns", async () => {
    // Arrange
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, spawner, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000

    // Act
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "restart ping write")
    // The superseded child's SIGTERM exit arrives only after the replacement
    // spawned; it must not clear the replacement or reject its in-flight ping.
    first.emit("exit", "SIGTERM", null)
    respond(second, { id: "req-3", result: pingInfo() })
    const result = await ensured

    // Assert
    assert.equal(result.restarted, true)
    assert.deepEqual(first.killSignals, ["SIGTERM"])
    assert.equal(spawner.calls.length, 2)
    assert.equal(second.writes.length, 1)
    client.stop()
})

test("ensure keeps the replacement tracked after the superseded child exits", async () => {
    // Arrange
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, spawner, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "restart ping write")
    first.emit("exit", "SIGTERM", null)
    respond(second, { id: "req-3", result: pingInfo() })
    await ensured

    // Act
    const pinged = client.ping()
    await waitFor(() => second.writes.length === 2, "replacement reuse write")
    respond(second, { id: "req-4", result: pingInfo() })
    const ping = await pinged

    // Assert
    assert.equal(ping.ok, true)
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

defineEnginePortContracts()

// Read retry, concurrent capability gate, and rpc_failed logging. Kind: collaboration
// tests against the owned spawn, clock, and log-sink ports; no real process or timer.
function recordingSleep() {
    const delays: number[] = []
    return {
        delays,
        sleep: async (ms: number) => {
            delays.push(ms)
        },
    }
}

function requestOf(child: FakeChild, index: number): { id: string; method: string; concurrent?: boolean } {
    return JSON.parse(child.writes[index])
}

test("a read that times out is retried after backoff and then succeeds", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const first = new FakeChild()
    const second = new FakeChild()
    const pause = recordingSleep()
    const { client } = makeClient({
        children: [first, second],
        readTimeoutMs: 2_000,
        readRetryDelaysMs: [250, 1_000, 3_000],
        sleep: pause.sleep,
    })
    const result = client.call("board_tasks")
    await waitFor(() => first.writes.length === 1, "first write")

    // Act
    t.mock.timers.tick(2_000)
    await waitFor(() => second.writes.length === 1, "retry write")
    respond(second, { id: "req-2", result: [{ id: "T-1" }] })

    // Assert
    assert.deepEqual(await result, [{ id: "T-1" }])
    assert.deepEqual(pause.delays, [250])
    client.stop()
})

test("a read rejected as busy is retried until the engine answers", async () => {
    // Arrange
    const child = new FakeChild()
    const pause = recordingSleep()
    const { client } = makeClient({ children: [child], readRetryDelaysMs: [250, 1_000, 3_000], sleep: pause.sleep })
    const result = client.call("status")
    await waitFor(() => child.writes.length === 1, "first write")
    respond(child, { id: "req-1", error: { message: "engine busy running deliver", code: "busy" } })
    await waitFor(() => child.writes.length === 2, "second write")

    // Act
    respond(child, { id: "req-2", error: { message: "engine busy running deliver", code: "busy" } })
    await waitFor(() => child.writes.length === 3, "third write")
    respond(child, { id: "req-3", result: { ok: true } })

    // Assert
    assert.deepEqual(await result, { ok: true })
    assert.deepEqual(pause.delays, [250, 1_000])
    client.stop()
})

test("a read gives up after the configured retries and surfaces the last error", async () => {
    // Arrange
    const child = new FakeChild()
    const pause = recordingSleep()
    const { client } = makeClient({ children: [child], readRetryDelaysMs: [10], sleep: pause.sleep })
    const result = client.call("status").then(
        () => undefined,
        (error: unknown) => error,
    )
    await waitFor(() => child.writes.length === 1, "first write")
    respond(child, { id: "req-1", error: { message: "busy", code: "busy" } })
    await waitFor(() => child.writes.length === 2, "second write")

    // Act
    respond(child, { id: "req-2", error: { message: "busy again", code: "busy" } })

    // Assert
    assert.equal(((await result) as Error).message, "busy again")
    assert.equal(child.writes.length, 2)
    client.stop()
})

test("a read stops retrying once the retry budget would be exceeded", async () => {
    // Arrange
    const child = new FakeChild()
    let now = 0
    const { client } = makeClient({
        children: [child],
        readRetryDelaysMs: [250, 1_000],
        readRetryBudgetMs: 1_000,
        sleep: async (ms) => {
            now += ms
        },
        ports: { clock: { now: () => now } },
    })
    const result = client.call("status").then(
        () => undefined,
        (error: unknown) => error,
    )
    await waitFor(() => child.writes.length === 1, "first write")
    respond(child, { id: "req-1", error: { message: "busy", code: "busy" } })
    await waitFor(() => child.writes.length === 2, "second write")

    // Act
    respond(child, { id: "req-2", error: { message: "still busy", code: "busy" } })

    // Assert
    assert.equal(((await result) as Error).message, "still busy")
    assert.equal(child.writes.length, 2)
    client.stop()
})

test("a real engine error is not retried", async () => {
    // Arrange
    const child = new FakeChild()
    const pause = recordingSleep()
    const { client } = makeClient({ children: [child], readRetryDelaysMs: [250], sleep: pause.sleep })
    const result = client.call("board_tasks")
    await waitFor(() => child.writes.length === 1, "first write")

    // Act
    respond(child, { id: "req-1", error: { message: "fleet board is not initialized", code: "fleet_error" } })

    // Assert
    await assert.rejects(result, /not initialized/)
    assert.deepEqual(pause.delays, [])
    assert.equal(child.writes.length, 1)
    client.stop()
})

test("identical reads in flight share one engine request", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const first = client.call("board_tasks", { a: 1 })
    const second = client.call("board_tasks", { a: 1 })
    await waitFor(() => child.writes.length === 1, "single write")

    // Act
    respond(child, { id: "req-1", result: ["row"] })

    // Assert
    assert.deepEqual(await Promise.all([first, second]), [["row"], ["row"]])
    assert.equal(child.writes.length, 1)
    client.stop()
})

test("reads send the concurrent flag only after the engine advertises the capability", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const before = client.call("status")
    await waitFor(() => child.writes.length === 1, "pre-ping read")
    respond(child, { id: "req-1", result: {} })
    await before
    const ping = client.ping()
    await waitFor(() => child.writes.length === 2, "ping write")
    respond(child, { id: "req-2", result: pingInfo({ capabilities: ["concurrent_requests"] }) })
    await ping

    // Act
    const after = client.call("status")
    await waitFor(() => child.writes.length === 3, "post-ping read")
    respond(child, { id: "req-3", result: {} })
    await after

    // Assert
    assert.equal(requestOf(child, 0).concurrent, undefined)
    assert.equal(requestOf(child, 2).concurrent, true)
    client.stop()
})

test("writes and long methods never send the concurrent flag or retry", async () => {
    // Arrange
    const child = new FakeChild()
    const pause = recordingSleep()
    const { client } = makeClient({ children: [child], readRetryDelaysMs: [250], sleep: pause.sleep })
    const ping = client.ping()
    await waitFor(() => child.writes.length === 1, "ping write")
    respond(child, { id: "req-1", result: pingInfo({ capabilities: ["concurrent_requests"] }) })
    await ping
    const methods = ["add", "deliver", "restore", "import", "loop_tick", "sync_now"]
    const outcomes: unknown[] = []

    // Act
    for (const [index, method] of methods.entries()) {
        const call = client.call(method).then(
            () => "ok",
            (error: unknown) => (error as Error).message,
        )
        await waitFor(() => child.writes.length === index + 2, `${method} write`)
        respond(child, { id: `req-${index + 2}`, error: { message: "busy", code: "busy" } })
        outcomes.push(await call)
    }

    // Assert
    assert.deepEqual(
        methods.map((_, index) => requestOf(child, index + 1).concurrent),
        methods.map(() => undefined),
    )
    assert.equal(child.writes.length, methods.length + 1)
    assert.deepEqual(pause.delays, [])
    assert.deepEqual(
        outcomes,
        methods.map(() => "busy"),
    )
    client.stop()
})

test("a failed read logs plugin.engine.rpc_failed with class, attempt, and holder but no params", async () => {
    // Arrange
    const child = new FakeChild()
    const records: Array<{ origin: string; record: { event: string; attrs: Record<string, unknown> } }> = []
    const pluginLog: EngineLogSink = {
        enqueue: (origin, record) => {
            records.push({ origin, record: record as (typeof records)[number]["record"] })
            return true
        },
    }
    const { client } = makeClient({ children: [child], logging: true, pluginLog })
    const result = client.call("show", { id: "T-secret", token: "s3cret" })
    await waitFor(() => child.writes.length === 1, "write")

    // Act
    respond(child, { id: "req-1", error: { message: "engine busy running deliver", code: "busy" } })
    await result.catch(() => undefined)

    // Assert
    const failed = records.filter((entry) => entry.record.event === "plugin.engine.rpc_failed")
    assert.deepEqual(failed, [
        {
            origin: "plugin",
            record: {
                event: "plugin.engine.rpc_failed",
                attrs: {
                    method: "show",
                    duration_ms: 0,
                    error_class: "busy",
                    attempt: 1,
                    busy_method: "deliver",
                },
            },
        },
    ])
    assert.doesNotMatch(JSON.stringify(failed), /s3cret|T-secret/)
    client.stop()
})

test("a timeout with a long holder logs the holder method and age", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    let now = 0
    const records: Array<{ record: { event: string; attrs: Record<string, unknown> } }> = []
    const pluginLog: EngineLogSink = {
        enqueue: (_origin, record) => {
            records.push({ record: record as (typeof records)[number]["record"] })
            return true
        },
    }
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 2_000,
        logging: true,
        pluginLog,
        ports: { clock: { now: () => now } },
    })
    void client.call("deliver").catch(() => undefined)
    await waitFor(() => child.writes.length === 1, "long write")
    now = 42_000
    const read = client.call("_Odd.method").catch(() => undefined)
    await waitFor(() => child.writes.length === 2, "read write")

    // Act
    t.mock.timers.tick(2_000)
    await read

    // Assert
    const failed = records.filter((entry) => entry.record.event === "plugin.engine.rpc_failed")
    assert.deepEqual(failed[0]?.record.attrs, {
        method: "m_odd.method",
        duration_ms: 0,
        error_class: "timeout",
        attempt: 1,
        busy_method: "deliver",
        busy_age_ms: 42_000,
    })
    client.stop()
})

test("the busy holder is the oldest of several long requests", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    let now = 0
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 2_000,
        ports: { clock: { now: () => now } },
    })
    void client.call("deliver").catch(() => undefined)
    await waitFor(() => child.writes.length === 1, "first long write")
    now = 1_000
    void client.call("integrate").catch(() => undefined)
    await waitFor(() => child.writes.length === 2, "second long write")
    now = 5_000
    const read = client.call("board_tasks")
    await waitFor(() => child.writes.length === 3, "read write")

    // Act
    t.mock.timers.tick(2_000)

    // Assert
    const error = (await read.then(
        () => undefined,
        (cause: unknown) => cause,
    )) as EngineTimeoutError
    assert.deepEqual(error.busy, { method: "deliver", ageMs: 5_000 })
    client.stop()
})

test("a timeout error without a known holder says a long request is running", () => {
    // Arrange / Act
    const error = new EngineTimeoutError("status", 10_000, false)

    // Assert
    assert.match(error.message, /a long request is still running/)
})

test("a timeout while a long request runs names that request and its age", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    let now = 0
    const { client } = makeClient({
        children: [child],
        readTimeoutMs: 2_000,
        ports: { clock: { now: () => now } },
    })
    void client.call("deliver").catch(() => undefined)
    await waitFor(() => child.writes.length === 1, "long write")
    now = 42_000
    const read = client.call("board_tasks")
    await waitFor(() => child.writes.length === 2, "read write")

    // Act
    t.mock.timers.tick(2_000)

    // Assert
    const error = (await read.then(
        () => undefined,
        (cause: unknown) => cause,
    )) as EngineTimeoutError
    assert.deepEqual(error.busy, { method: "deliver", ageMs: 42_000 })
    assert.match(error.message, /engine busy with deliver \(42s\)/)
    assert.deepEqual(classifyEngineError(error), {
        errorClass: "timeout",
        busyMethod: "deliver",
        busyAgeMs: 42_000,
    })
    client.stop()
})

test("classifyEngineError and describeEngineFailure name the real reason", () => {
    // Arrange
    const engineError = Object.assign(new Error("bad params"), { engineError: true })
    const busyText = new Error("engine busy running loop_tick")
    const busyCode = Object.assign(new Error("later"), { code: "busy" })
    const slowMinutes = new EngineTimeoutError("status", 10_000, false, { method: "quota", ageMs: 180_000 })

    // Act
    const results = [engineError, busyText, busyCode, new Error("socket closed"), "boom", null, slowMinutes].map(
        (error) => classifyEngineError(error),
    )

    // Assert
    assert.deepEqual(results, [
        { errorClass: "engine" },
        { errorClass: "busy", busyMethod: "loop_tick" },
        { errorClass: "busy" },
        { errorClass: "transport" },
        { errorClass: "transport" },
        { errorClass: "transport" },
        { errorClass: "timeout", busyMethod: "quota", busyAgeMs: 180_000 },
    ])
    assert.equal(describeEngineFailure(busyText), "engine busy with loop_tick: engine busy running loop_tick")
    assert.equal(describeEngineFailure(busyCode), "engine busy: later")
    assert.equal(describeEngineFailure(engineError), "engine error: bad params")
    assert.equal(describeEngineFailure(new Error("x")), "engine transport: x")
    assert.match(describeEngineFailure(slowMinutes), /^engine timeout with quota: .*engine busy with quota \(3m\)/)
})

test("isReadMethod accepts only short read-only methods", () => {
    // Arrange
    const methods = ["board_tasks", "status", "add", "deliver", "ping", "open_attachment", "loop_decision"]

    // Act
    const flags = methods.map((method) => isReadMethod(method))

    // Assert
    assert.deepEqual(flags, [true, true, false, false, false, false, false])
})

// Per-request deadlines against a pending long command, and the serial fallback.
// Kind: collaboration tests against the owned spawn and clock ports; no real process or timer.
async function advertiseConcurrency(child: FakeChild, client: ReturnType<typeof makeClient>["client"]): Promise<void> {
    const ping = client.ping()
    await waitFor(() => child.writes.length === 1, "ping write")
    respond(child, { id: "req-1", result: pingInfo({ capabilities: ["concurrent_requests"] }) })
    await ping
}

test("parallel reads each time out at the read deadline while a long command stays pending", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], readTimeoutMs: 2_000, longTimeoutMs: 600_000 })
    await advertiseConcurrency(child, client)
    let longSettled = false
    void client.call("deliver").then(
        () => (longSettled = true),
        () => (longSettled = true),
    )
    await waitFor(() => child.writes.length === 2, "long write")
    const reads = ["board_tasks", "status", "board_tasks", "status"].map((method, index) =>
        client.call(method, { index }).then(
            () => undefined,
            (cause: unknown) => cause as EngineTimeoutError,
        ),
    )
    await waitFor(() => child.writes.length === 6, "read writes")

    // Act
    t.mock.timers.tick(2_000)
    const errors = await Promise.all(reads)

    // Assert
    assert.deepEqual(
        errors.map((error) => error?.busy?.method),
        ["deliver", "deliver", "deliver", "deliver"],
    )
    assert.ok(
        errors.every((error) => error instanceof EngineTimeoutError && /engine busy with deliver/.test(error.message)),
    )
    assert.deepEqual(
        [2, 3, 4, 5].map((index) => requestOf(child, index).concurrent),
        [true, true, true, true],
    )
    assert.equal(longSettled, false)
    assert.equal(child.killed, false)
    client.stop()
})

test("the long command still times out at its own deadline after reads gave up", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child], readTimeoutMs: 2_000, longTimeoutMs: 600_000 })
    await advertiseConcurrency(child, client)
    const long = client.call("deliver").then(
        () => undefined,
        (cause: unknown) => cause as EngineTimeoutError,
    )
    await waitFor(() => child.writes.length === 2, "long write")

    // Act
    t.mock.timers.tick(599_999)
    const early = child.killed
    t.mock.timers.tick(1)
    const error = await long

    // Assert
    assert.equal(early, false)
    assert.ok(error instanceof EngineTimeoutError)
    assert.equal(error.busy, null)
    assert.equal(child.killed, true)
})

test("without the capability reads go out serially without the concurrent flag and the busy reply names the holder", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    void client.call("deliver").catch(() => undefined)
    await waitFor(() => child.writes.length === 1, "long write")
    const reads = [0, 1, 2].map((index) =>
        client.call("board_tasks", { index }).then(
            () => undefined,
            (cause: unknown) => cause,
        ),
    )
    await waitFor(() => child.writes.length === 4, "read writes")

    // Act
    for (const index of [1, 2, 3]) {
        respond(child, { id: `req-${index + 1}`, error: { message: "engine busy running deliver", code: "busy" } })
    }
    const errors = await Promise.all(reads)

    // Assert
    assert.deepEqual(
        [0, 1, 2, 3].map((index) => requestOf(child, index).concurrent),
        [undefined, undefined, undefined, undefined],
    )
    assert.deepEqual(
        errors.map((error) => classifyEngineError(error)),
        [0, 1, 2].map(() => ({ errorClass: "busy", busyMethod: "deliver" })),
    )
    assert.equal(describeEngineFailure(errors[0]), "engine busy with deliver: engine busy running deliver")
    client.stop()
})

test("without the capability a read resolves once the engine is free", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const read = client.call("board_tasks")
    await waitFor(() => child.writes.length === 1, "read write")

    // Act
    respond(child, { id: "req-1", result: [{ id: "T-1" }] })

    // Assert
    assert.deepEqual(await read, [{ id: "T-1" }])
    assert.equal(requestOf(child, 0).concurrent, undefined)
    client.stop()
})
