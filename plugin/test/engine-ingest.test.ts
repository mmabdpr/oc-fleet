import assert from "node:assert/strict"
import { EventEmitter } from "node:events"
import { join } from "node:path"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION, EngineClient } from "../src/engine.ts"
import type { EngineCommand, EnginePing, EngineStat } from "../src/engine.ts"
import { PluginLog, type PluginLogRecord } from "../src/plugin-log.ts"
import { nodeFilesystem } from "../src/ports.ts"
import type { EngineEnvironment, EnginePorts, EngineProcess, EngineSpawnOptions } from "../src/ports.ts"

// Boundary kind (R-0003): collaboration tests between EngineClient and its
// engine-process port. A fake child process stands in for the stdio boundary,
// so tests observe spawn, write, timer, and kill effects without a real engine.

const FAKE_ENGINE: EngineCommand = { command: "fake-engine", args: ["--fake"], label: "fake-engine" }
const RECORD: PluginLogRecord = { event: "plugin.rpc.call", attrs: { method: "ping" } }

class FakeStream extends EventEmitter {
    encoding: string | null = null

    setEncoding(encoding: string): this {
        this.encoding = encoding
        return this
    }
}

type WriteMode = "ok" | "defer" | "error"

class FakeChild extends EventEmitter implements EngineProcess {
    pid = 4242
    killed = false
    readonly writes: string[] = []
    readonly killSignals: Array<string | undefined> = []
    readonly stdout = new FakeStream()
    readonly stderr = new FakeStream()
    readonly stdin: { writable: boolean; write: (data: string, callback?: (error?: Error | null) => void) => boolean }
    private readonly writeMode: WriteMode
    private readonly writeError: Error | undefined
    private readonly deferred: Array<(error?: Error | null) => void> = []

    constructor(options: { writable?: boolean; writeMode?: WriteMode; writeError?: Error } = {}) {
        super()
        this.writeMode = options.writeMode ?? "ok"
        this.writeError = options.writeError
        this.stdin = {
            writable: options.writable ?? true,
            write: (data, callback) => this.onWrite(data, callback),
        }
    }

    deliverWriteError(error: Error): void {
        for (const callback of this.deferred.splice(0)) callback(error)
    }

    kill(signal?: string | number): boolean {
        this.killSignals.push(typeof signal === "string" ? signal : undefined)
        this.killed = true
        return true
    }

    private onWrite(data: string, callback?: (error?: Error | null) => void): boolean {
        this.writes.push(data)
        if (this.writeMode === "error") {
            callback?.(this.writeError ?? new Error("write failed"))
            return true
        }
        if (this.writeMode === "defer") {
            if (callback) this.deferred.push(callback)
            return true
        }
        callback?.(null)
        return true
    }
}

type SpawnCall = { readonly command: string; readonly args: readonly string[]; readonly options: EngineSpawnOptions }

function makeClient(options: { children?: FakeChild[]; idleStopMs?: number; requestTimeoutMs?: number } = {}) {
    const root = "/tmp/oc-fleet-engine-ingest-test"
    const children = options.children ?? [new FakeChild()]
    const spawnCalls: SpawnCall[] = []
    let next = 0
    const environment: EngineEnvironment = {
        variable: () => undefined,
        variables: (overrides) => ({ ...overrides }),
        home: () => "/home/tester",
        join: (...segments) => join(...segments),
        moduleDirectory: () => "/repo/plugin/src",
        exists: () => false,
        statMtime: () => null,
    }
    const ports: EnginePorts = {
        spawn: (command, args, spawnOptions) => {
            spawnCalls.push({ command, args, options: spawnOptions })
            const child = children[next]
            next += 1
            if (!child) throw new Error("unexpected engine spawn")
            return child
        },
        clock: { now: () => 1_000 },
        environment,
        filesystem: nodeFilesystem,
    }
    const statMtime: EngineStat = () => null
    const client = new EngineClient(root, {
        logging: false,
        ports,
        engineCommand: () => FAKE_ENGINE,
        statMtime,
        requestTimeoutMs: options.requestTimeoutMs ?? 600_000,
        idleStopMs: options.idleStopMs ?? 600_000,
    })
    return { client, children, spawnCalls, root }
}

async function waitFor(predicate: () => boolean, label = "condition"): Promise<void> {
    for (let attempt = 0; attempt < 100; attempt += 1) {
        if (predicate()) return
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

async function pingWithCapabilities(client: EngineClient, child: FakeChild, capabilities?: string[]) {
    const before = child.writes.length
    const pending = client.ping()
    await waitFor(() => child.writes.length === before + 1, "ping write")
    const request = JSON.parse(child.writes.at(-1) ?? "{}") as { id?: string }
    respond(child, {
        id: request.id,
        result: pingInfo(capabilities === undefined ? {} : { capabilities }),
    })
    return await pending
}

test("ingest returns no_engine without spawning when no child is attached", async () => {
    // Arrange
    const { client, spawnCalls } = makeClient()

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_engine" })
    assert.equal(spawnCalls.length, 0)
})

test("ingest treats a killed attached child as no_engine without spawning a replacement", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    child.killed = true

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_engine" })
    assert.equal(spawnCalls.length, 1)
})

test("ping caches log_ingest capability and ingest writes a root-scoped batch without spawning", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls, root } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const pending = client.ingest([RECORD], "gui")
    await waitFor(() => child.writes.length === 2, "ingest write")
    const request = JSON.parse(child.writes[1]) as {
        id: string
        method: string
        params: { root: string; origin: string; records: PluginLogRecord[] }
    }
    respond(child, {
        id: request.id,
        result: { accepted: 1, filtered: 0, dropped: 0, stored: true },
    })
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(request.method, "log_ingest")
    assert.equal(request.params.root, root)
    assert.equal(request.params.origin, "gui")
    assert.deepEqual(request.params.records, [RECORD])
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("ensure caches capabilities from its ping but omits them from the ensure result", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })

    // Act
    const pending = client.ensure()
    await waitFor(() => child.writes.length === 1, "ensure ping write")
    respond(child, { id: "req-1", result: pingInfo({ capabilities: ["log_ingest"] }) })
    const ensured = await pending
    const ingest = client.ingest([RECORD], "plugin")

    // Assert
    await waitFor(() => child.writes.length === 2, "ingest write")
    assert.equal(ensured.restarted, false)
    assert.equal(Object.hasOwn(ensured, "capabilities"), false)
    assert.equal(spawnCalls.length, 1)
    const request = JSON.parse(child.writes[1]) as { id: string }
    respond(child, { id: request.id, result: { stored: true, accepted: 1, filtered: 0, dropped: 0 } })
    assert.deepEqual(await ingest, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
})

test("ingest drops with no_capability when ping omits log_ingest and does not write", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child)

    // Act
    const result = await client.ingest([RECORD], "tui")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_capability" })
    assert.equal(child.writes.length, 1)
})

test("capability-gated ingest surfaces a no_capability drop through PluginLog", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["other_capability"])
    const log = new PluginLog({
        clock: { now: () => 0 },
        timer: {
            setTimeout: () => 1,
            clearTimeout: () => undefined,
        },
        transport: {
            ingest: (records, origin) => client.ingest(records, origin),
        },
    })
    log.enqueue("gui", RECORD)

    // Act
    await log.flush()

    // Assert
    assert.equal(log.stats().droppedByReason.no_capability, 1)
    assert.equal(child.writes.length, 1)
})

test("ingest is a busy no-op while one batch is already in flight", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const first = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "first ingest write")

    // Act
    const second = await client.ingest([RECORD], "gui")

    // Assert
    assert.deepEqual(second, { stored: false, reason: "engine_busy" })
    assert.equal(child.writes.length, 2)
    const request = JSON.parse(child.writes[1]) as { id: string }
    respond(child, { id: request.id, result: { stored: true, accepted: 1, filtered: 0, dropped: 0 } })
    assert.deepEqual(await first, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
})

test("unknown_method on ingest marks the capability absent and drops as rejected without restarting", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")
    const request = JSON.parse(child.writes[1]) as { id: string }

    // Act
    respond(child, { id: request.id, error: { message: "unknown method: log_ingest" } })
    const result = await pending
    const followUp = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "rejected" })
    assert.deepEqual(followUp, { stored: false, reason: "no_capability" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
    assert.equal(child.writes.length, 2)
})

test("unknown_method error code also marks capability absent without restarting", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")
    const request = JSON.parse(child.writes[1]) as { id: string }

    // Act
    respond(child, { id: request.id, error: { message: "bad method", code: "unknown_method" } })
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: false, reason: "rejected" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("other engine errors reject the batch but keep the capability cached", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const first = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")
    const firstRequest = JSON.parse(child.writes[1]) as { id: string }
    respond(child, { id: firstRequest.id, error: { message: "bad params", code: "invalid_params" } })
    const firstResult = await first

    // Act
    const second = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 3, "second ingest write")
    const secondRequest = JSON.parse(child.writes[2]) as { id: string }
    respond(child, { id: secondRequest.id, result: { stored: true, accepted: 1, filtered: 0, dropped: 0 } })
    const secondResult = await second

    // Assert
    assert.deepEqual(firstResult, { stored: false, reason: "rejected" })
    assert.deepEqual(secondResult, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
})

test("stored:false maps to store_unavailable and malformed stored replies map to transport_error", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const first = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "first ingest write")
    const firstRequest = JSON.parse(child.writes[1]) as { id: string }
    respond(child, { id: firstRequest.id, result: { stored: false } })
    const firstResult = await first

    // Act
    const second = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 3, "second ingest write")
    const secondRequest = JSON.parse(child.writes[2]) as { id: string }
    respond(child, { id: secondRequest.id, result: null })
    const secondResult = await second

    // Assert
    assert.deepEqual(firstResult, { stored: false, reason: "store_unavailable" })
    assert.deepEqual(secondResult, { stored: false, reason: "transport_error" })
})

test("stored replies with missing numeric counters default them to zero and non-true stored flags fail", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const first = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "first ingest write")
    const firstRequest = JSON.parse(child.writes[1]) as { id: string }
    respond(child, { id: firstRequest.id, result: { stored: true } })
    const firstResult = await first

    // Act
    const second = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 3, "second ingest write")
    const secondRequest = JSON.parse(child.writes[2]) as { id: string }
    respond(child, { id: secondRequest.id, result: { stored: "yes" } })
    const secondResult = await second

    // Assert
    assert.deepEqual(firstResult, { stored: true, accepted: 0, filtered: 0, dropped: 0 })
    assert.deepEqual(secondResult, { stored: false, reason: "transport_error" })
})

test("a non-writable stdin returns transport_error without writing or spawning", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    child.stdin.writable = false

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
    assert.equal(child.writes.length, 1)
    assert.equal(spawnCalls.length, 1)
})

test("ingest maps a write callback error to transport_error", async () => {
    // Arrange
    const child = new FakeChild({ writeMode: "defer" })
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "plugin")

    // Act
    child.deliverWriteError(new Error("broken pipe"))
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
})

test("ingest times out after one second and removes its pending request", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child], idleStopMs: 1_000_000 })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")

    // Act
    t.mock.timers.tick(1_000)
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("ingest never resets the idle-stop timer", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child], idleStopMs: 10, requestTimeoutMs: 100_000 })
    await pingWithCapabilities(client, child, ["log_ingest"])
    t.mock.timers.tick(9)
    const pending = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")
    t.mock.timers.tick(1)
    const request = JSON.parse(child.writes[1]) as { id: string }

    // Act
    respond(child, { id: request.id, result: { stored: true, accepted: 1, filtered: 0, dropped: 0 } })
    await pending
    t.mock.timers.tick(9)

    // Assert
    assert.deepEqual(child.killSignals, [])
    t.mock.timers.tick(1)
    assert.deepEqual(child.killSignals, ["SIGTERM"])
    assert.equal(spawnCalls.length, 1)
})

test("stop and child exit clear cached capabilities before the next child is used", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const third = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second, third] })
    await pingWithCapabilities(client, first, ["log_ingest"])

    // Act
    first.emit("exit", 0, null)
    const status = client.call("status")
    await waitFor(() => second.writes.length === 1, "status write")
    respond(second, { id: "req-2", result: { ok: true } })
    await status
    const afterExit = await client.ingest([RECORD], "plugin")
    await pingWithCapabilities(client, second, ["log_ingest"])
    client.stop("requested")
    client.stop("again")
    const restored = client.call("status")
    await waitFor(() => third.writes.length === 1, "restart status write")
    const thirdRequest = JSON.parse(third.writes[0]) as { id: string }
    respond(third, { id: thirdRequest.id, result: { ok: true } })
    await restored
    const afterStop = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(afterExit, { stored: false, reason: "no_capability" })
    assert.deepEqual(afterStop, { stored: false, reason: "no_capability" })
    assert.equal(spawnCalls.length, 3)
})

test("ensure restart clears the old child capability and caches the new ping capability", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second] })
    await pingWithCapabilities(client, first, ["log_ingest"])

    // Act
    const ensuring = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    respond(first, {
        id: "req-2",
        result: pingInfo({ protocol: ENGINE_PROTOCOL - 1, capabilities: ["log_ingest"] }),
    })
    await waitFor(() => second.writes.length === 1, "restart ping write")
    respond(second, { id: "req-3", result: pingInfo() })
    const ensured = await ensuring
    const ingest = await client.ingest([RECORD], "plugin")

    // Assert
    assert.equal(ensured.restarted, true)
    assert.deepEqual(ingest, { stored: false, reason: "no_capability" })
    assert.deepEqual(first.killSignals, ["SIGTERM"])
    assert.equal(spawnCalls.length, 2)
})

test("a child exit rejects an in-flight ingest with transport_error without spawning", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "tui")
    await waitFor(() => child.writes.length === 2, "ingest write")

    // Act
    child.emit("exit", 1, null)
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
    assert.equal(spawnCalls.length, 1)
})
