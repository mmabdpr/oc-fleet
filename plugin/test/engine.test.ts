import assert from "node:assert/strict"
import { EventEmitter } from "node:events"
import { join } from "node:path"
import test from "node:test"
import {
    ENGINE_PROTOCOL,
    ENGINE_STOP_GRACE_MS,
    ENGINE_VERSION,
    EngineClient,
    engineBuildId,
    engineFor,
    isUnknownMethod,
    resolveEngine,
    type EngineCommand,
    type EngineLogSink,
    type EnginePing,
    type EngineStat,
} from "../src/engine.ts"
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
    endError?: Error
}

class FakeChild extends EventEmitter implements EngineProcess {
    pid = 4242
    killed = false
    readonly writes: string[] = []
    readonly killSignals: Array<string | undefined> = []
    readonly stdout = new FakeStream()
    readonly stderr = new FakeStream()
    ended = false
    endCalls = 0
    readonly stdin: {
        writable: boolean
        write: (data: string, callback?: (error?: Error | null) => void) => boolean
        end: () => void
    }
    private readonly writeMode: WriteMode
    private readonly writeError?: Error
    private readonly throwValue?: unknown
    private readonly endError?: Error
    private readonly deferred: Array<(error?: Error | null) => void> = []

    constructor(options: FakeChildOptions = {}) {
        super()
        this.writeMode = options.writeMode ?? "ok"
        this.writeError = options.writeError
        this.throwValue = options.throwValue
        this.endError = options.endError
        this.stdin = {
            writable: options.writable ?? true,
            write: (data, callback) => this.onWrite(data, callback),
            end: () => {
                this.ended = true
                this.endCalls += 1
                if (this.endError) throw this.endError
            },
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
    idleStopMs?: number
    ports?: Partial<EnginePorts>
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
        requestTimeoutMs: options.requestTimeoutMs ?? 600_000,
        idleStopMs: options.idleStopMs ?? 600_000,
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
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    // Act
    const result = client.call("brand_new_method")
    await waitFor(() => first.writes.length === 1, "first request write")
    respond(first, { id: "req-1", error: { message: "unknown method: brand_new_method" } })
    await waitFor(() => second.writes.length === 1, "retry request write")
    respond(second, { id: "req-2", result: "retried" })
    const retried = await result

    // Assert
    assert.equal(retried, "retried")
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

test("call retries an unknown-method error reported by code", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawner } = makeClient({ children: [first, second] })

    // Act
    const result = client.call("another_new_method")
    await waitFor(() => first.writes.length === 1, "first request write")
    respond(first, { id: "req-1", error: { message: "bad method", code: "unknown_method" } })
    await waitFor(() => second.writes.length === 1, "retry request write")
    respond(second, { id: "req-2", result: "ok" })
    const retried = await result

    // Assert
    assert.equal(retried, "ok")
    assert.equal(spawner.calls.length, 2)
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

test("call times out and ignores a late write callback", async (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild({ writeMode: "defer" })
    const { client } = makeClient({ children: [child], requestTimeoutMs: 25, idleStopMs: 1_000_000 })

    const result = client.call("slow")
    await waitFor(() => child.writes.length === 1, "request write")
    t.mock.timers.tick(25)
    await assert.rejects(result, /oc-fleet engine timed out on slow/)

    child.deliverWriteError(new Error("late failure"))
    assert.deepEqual(child.killSignals, [])
    client.stop()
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

test("stop closes stdin and rejects pending calls without an immediate signal", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const first = client.call("one")
    const second = client.call("two")
    await waitFor(() => child.writes.length === 2, "request writes")

    // Act
    client.stop("shutdown")

    // Assert
    await assert.rejects(first, /oc-fleet engine stopped/)
    await assert.rejects(second, /oc-fleet engine stopped/)
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, [])
})

test("repeat stop does not close or signal the child again", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")
    client.stop("first")

    // Act
    client.stop("again")

    // Assert
    assert.equal(child.ended, true)
    assert.equal(child.endCalls, 1)
    assert.deepEqual(child.killSignals, [])
})

test("stop force kills a child that stays alive past the grace period", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")
    client.stop("shutdown")

    // Act
    t.mock.timers.tick(ENGINE_STOP_GRACE_MS)

    // Assert
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, ["SIGKILL"])
})

test("stop cancels forced termination when the child exits within grace", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")
    client.stop("shutdown")
    child.emit("exit", 0, null)

    // Act
    t.mock.timers.tick(ENGINE_STOP_GRACE_MS)

    // Assert
    assert.deepEqual(child.killSignals, [])
})

test("stop still schedules forced termination when stdin close throws", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild({ endError: new Error("stdin closed") })
    const { client } = makeClient({ children: [child] })
    const result = client.call("ping")
    await waitFor(() => child.writes.length === 1, "request write")
    respond(child, { id: "req-1", result: "ok" })
    assert.equal(await result, "ok")
    client.stop("shutdown")

    // Act
    t.mock.timers.tick(ENGINE_STOP_GRACE_MS)

    // Assert
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, ["SIGKILL"])
})

test("default request timeout keeps a stalled engine tool call pending just before 600 seconds", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const spawner = fakeSpawn([child])
    const client = new EngineClient("/tmp/oc-fleet-engine-timeout-boundary-test", {
        logging: false,
        ports: testPorts({ spawn: spawner.spawn }),
        engineCommand: () => FAKE_ENGINE,
        statMtime: () => null,
        idleStopMs: 1_000_000,
    })
    let settled = false
    const pending = client.call("tool", { name: "fleet_quota", input: { refresh: true } })
    const observed = pending.then(
        () => {
            settled = true
        },
        () => {
            settled = true
        },
    )
    await waitFor(() => child.writes.length === 1, "tool request write")

    // Act
    t.mock.timers.tick(599_999)
    await Promise.resolve()

    // Assert
    assert.equal(settled, false)
    client.stop()
    await observed
})

test("default request timeout rejects a stalled engine tool call at 600 seconds", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const spawner = fakeSpawn([child])
    const client = new EngineClient("/tmp/oc-fleet-engine-timeout-test", {
        logging: false,
        ports: testPorts({ spawn: spawner.spawn }),
        engineCommand: () => FAKE_ENGINE,
        statMtime: () => null,
        idleStopMs: 1_000_000,
    })
    const pending = client.call("tool", { name: "fleet_quota", input: { refresh: true } })
    await waitFor(() => child.writes.length === 1, "tool request write")

    // Act
    t.mock.timers.tick(600_000)

    // Assert
    await assert.rejects(pending, /oc-fleet engine timed out on tool/)
    client.stop()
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
    assert.equal(child.ended, false)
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
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, [])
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
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, [])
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

test("engineFor replacement closes the old engine stdin before forced termination", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const registry = globalThis as typeof globalThis & {
        __ocFleetEngine?: EngineClient
    }
    const first = new FakeChild()
    const spawner = fakeSpawn([first])
    const existing = new EngineClient("/stale", {
        logging: false,
        engineCommand: () => FAKE_ENGINE,
        statMtime: () => ({ mtimeMs: 1 }),
        idleStopMs: 1_000_000,
        ports: testPorts({ spawn: spawner.spawn }),
    })
    const ping = existing.ping()
    await waitFor(() => first.writes.length === 1, "old engine ping write")
    respond(first, { id: "req-1", result: pingInfo() })
    await ping
    registry.__ocFleetEngine = existing
    let replacement: EngineClient | undefined

    try {
        // Act
        replacement = engineFor("/fresh", {
            engineCommand: () => FAKE_ENGINE,
            statMtime: () => ({ mtimeMs: 2 }),
            ports: testPorts(),
        })

        // Assert
        assert.notEqual(replacement, existing)
        assert.equal(first.ended, true)
        assert.deepEqual(first.killSignals, [])
    } finally {
        replacement?.stop()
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
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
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

test("ensure ignores a retired child's late stdout while its replacement request is pending", async () => {
    // Arrange
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, spawner, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "replacement ping write")

    // Act
    first.stdout.emit(
        "data",
        `${JSON.stringify({ id: "req-3", result: pingInfo({ root: "/retired", version: "0.0.0", protocol: 0 }) })}\n`,
    )
    respond(second, { id: "req-3", result: pingInfo({ root: "/fresh" }) })
    const result = await ensured

    // Assert
    assert.equal(result.root, "/fresh")
    assert.equal(result.restarted, true)
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

test("ensure ignores a retired child's late stderr while its replacement request is pending", async (t) => {
    // Arrange
    const logged: string[] = []
    t.mock.method(console, "error", (...args: unknown[]) => {
        logged.push(args.map(String).join(" "))
    })
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "replacement ping write")

    // Act
    first.stderr.emit("data", "retired fatal: stale child\n")
    respond(second, { id: "req-3", result: pingInfo({ root: "/fresh" }) })
    const result = await ensured

    // Assert
    assert.equal(result.root, "/fresh")
    assert.equal(
        logged.some((line) => line.includes("retired fatal")),
        false,
    )
    client.stop()
})

test("ensure ignores a retired child's late error while its replacement request is pending", async () => {
    // Arrange
    const mtime: MutableMtime = { mtimeMs: 1_000 }
    const { client, spawner, first, second } = await arrangeRestartableClient(mtime)
    mtime.mtimeMs = 9_000
    const ensured = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, { id: "req-2", result: pingInfo() })
    await waitFor(() => second.writes.length === 1, "replacement ping write")

    // Act
    first.emit("error", new Error("retired spawn failure"))
    respond(second, { id: "req-3", result: pingInfo({ root: "/fresh" }) })
    const result = await ensured

    // Assert
    assert.equal(result.root, "/fresh")
    assert.equal(result.restarted, true)
    assert.equal(spawner.calls.length, 2)
    client.stop()
})

defineEnginePortContracts()
