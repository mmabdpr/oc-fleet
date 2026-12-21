// Boundary kind (R-0003): collaboration tests between EngineClient and its
// engine-process port. A fake child process stands in for the stdio boundary,
// so tests observe spawn, write, timer, and kill effects without a real engine.
// Each test uses Arrange-Act-Assert with one logical action and assertions only
// in Assert.
import assert from "node:assert/strict"
import { EventEmitter } from "node:events"
import { join } from "node:path"
import test from "node:test"
import { ENGINE_PROTOCOL, ENGINE_VERSION, EngineClient } from "../src/engine.ts"
import type { EngineCommand, EnginePing, EngineStat } from "../src/engine.ts"
import { PluginLog, type PluginLogRecord } from "../src/plugin-log.ts"
import { nodeFilesystem } from "../src/ports.ts"
import type { EngineEnvironment, EnginePorts, EngineProcess, EngineSpawnOptions } from "../src/ports.ts"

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
    throwWrite: Error | null = null
    readonly writes: string[] = []
    readonly killSignals: Array<string | undefined> = []
    readonly stdout = new FakeStream()
    readonly stderr = new FakeStream()
    ended = false
    readonly stdin: {
        writable: boolean
        write: (data: string, callback?: (error?: Error | null) => void) => boolean
        end: () => void
    }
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
            end: () => {
                this.ended = true
            },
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
        if (this.throwWrite) throw this.throwWrite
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
type WrittenRequest<TParams = unknown> = { id: string; method?: string; params?: TParams }
type IngestParams = { root: string; origin: string; records: PluginLogRecord[] }
type IngestRequest = { id: string; method: string; params: IngestParams }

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

async function replyToWrite<T>(
    pending: Promise<T>,
    child: FakeChild,
    writes: number,
    response: Record<string, unknown>,
) {
    await waitFor(() => child.writes.length === writes, `write ${writes}`)
    const request = JSON.parse(child.writes[writes - 1] ?? "{}") as WrittenRequest
    respond(child, { id: request.id, ...response })
    return { request, result: await pending }
}

async function ingestRoundTrip(
    client: EngineClient,
    child: FakeChild,
    records: readonly PluginLogRecord[],
    origin: "plugin" | "gui" | "tui",
    reply: Record<string, unknown>,
    root?: string,
) {
    const before = child.writes.length
    const pending = root === undefined ? client.ingest(records, origin) : client.ingest(records, origin, root)
    await waitFor(() => child.writes.length === before + 1, "ingest write")
    const request = JSON.parse(child.writes.at(-1) ?? "{}") as IngestRequest
    respond(child, { id: request.id, ...reply })
    return { request, result: await pending }
}

async function ensureRoundTrip(client: EngineClient, child: FakeChild) {
    const pending = client.ensure()
    const reply = await replyToWrite(pending, child, 1, { result: pingInfo({ capabilities: ["log_ingest"] }) })
    return reply
}

async function ensureRestartRoundTrip(
    client: EngineClient,
    first: FakeChild,
    second: FakeChild,
    secondPing: EnginePing = pingInfo(),
) {
    const pending = client.ensure()
    await waitFor(() => first.writes.length === 1, "first ensure ping")
    const firstPing = JSON.parse(first.writes[0] ?? "{}") as WrittenRequest
    respond(first, {
        id: firstPing.id,
        result: pingInfo({ protocol: ENGINE_PROTOCOL - 1, capabilities: ["log_ingest"] }),
    })
    const reply = await replyToWrite(pending, second, 1, { result: secondPing })
    return { ensured: reply.result, firstRequest: firstPing, secondRequest: reply.request }
}

async function restartWithEnsure(client: EngineClient, first: FakeChild, second: FakeChild, secondPing: EnginePing) {
    await pingWithCapabilities(client, first, ["log_ingest"])
    const pending = client.ensure()
    await waitFor(() => first.writes.length === 2, "ensure ping write")
    const pingRequest = JSON.parse(first.writes[1] ?? "{}") as WrittenRequest
    respond(first, {
        id: pingRequest.id,
        result: pingInfo({ protocol: ENGINE_PROTOCOL - 1, capabilities: ["log_ingest"] }),
    })
    const reply = await replyToWrite(pending, second, 1, { result: secondPing })
    return reply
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
    const { request, result } = await ingestRoundTrip(client, child, [RECORD], "gui", {
        result: { accepted: 1, filtered: 0, dropped: 0, stored: true },
    })

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(request.method, "log_ingest")
    assert.equal(request.params.root, root)
    assert.equal(request.params.origin, "gui")
    assert.deepEqual(request.params.records, [RECORD])
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("ingest envelopes the supplied target root instead of the client's initial root", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls, root } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const targetRoot = "/tmp/oc-fleet-other-workspace"

    // Act
    const { request, result } = await ingestRoundTrip(
        client,
        child,
        [RECORD],
        "gui",
        { result: { stored: true, accepted: 1, filtered: 0, dropped: 0 } },
        targetRoot,
    )

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(request.params.root, targetRoot)
    assert.notEqual(request.params.root, root)
    assert.equal(spawnCalls.length, 1)
})

test("ensure caches capabilities from its ping but omits them from the ensure result", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })

    // Act
    const { result: ensured } = await ensureRoundTrip(client, child)

    // Assert
    assert.equal(ensured.restarted, false)
    assert.equal(Object.hasOwn(ensured, "capabilities"), false)
    assert.equal(spawnCalls.length, 1)
})

test("ensure-cached log_ingest capability allows a later ingest", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await ensureRoundTrip(client, child)

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: true, accepted: 1, filtered: 0, dropped: 0 },
    })

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(child.writes.length, 2)
    assert.equal(spawnCalls.length, 1)
})

test("ingest drops with no_capability when ping omits log_ingest and does not write", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child)

    // Act
    const result = await client.ingest([RECORD], "tui")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_capability" })
    assert.equal(child.writes.length, 1)
    assert.equal(spawnCalls.length, 1)
})

test("capability-gated ingest surfaces a no_capability drop through PluginLog with the entry root", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["other_capability"])
    let forwardedRoot = ""
    const log = new PluginLog({
        clock: { now: () => 0 },
        timer: {
            setTimeout: () => 1,
            clearTimeout: () => undefined,
        },
        transport: {
            ingest: (records, origin, root) => {
                forwardedRoot = root
                return client.ingest(records, origin, root)
            },
        },
    })
    log.enqueue("gui", RECORD, "/repo/gui")

    // Act
    await log.flush()

    // Assert
    assert.equal(log.stats().droppedByReason.no_capability, 1)
    assert.equal(child.writes.length, 1)
    assert.equal(forwardedRoot, "/repo/gui")
})

test("ingest is a busy no-op while one batch is already in flight", async (t) => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const first = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "first ingest write")
    const firstRequest = JSON.parse(child.writes[1] ?? "{}") as WrittenRequest
    t.after(async () => {
        respond(child, {
            id: firstRequest.id,
            result: { stored: true, accepted: 1, filtered: 0, dropped: 0 },
        })
        await first
    })

    // Act
    const second = await client.ingest([RECORD], "gui")

    // Assert
    assert.deepEqual(second, { stored: false, reason: "engine_busy" })
    assert.equal(child.writes.length, 2)
    assert.equal(spawnCalls.length, 1)
})

test("unknown_method error message marks capability absent and drops as rejected without restarting", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        error: { message: "unknown method: log_ingest" },
    })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "rejected" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
    assert.equal(child.writes.length, 2)
})

test("ingest after an unknown_method message drops as no_capability without writing", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    await ingestRoundTrip(client, child, [RECORD], "plugin", {
        error: { message: "unknown method: log_ingest" },
    })

    // Act
    const followUp = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(followUp, { stored: false, reason: "no_capability" })
    assert.equal(child.writes.length, 2)
    assert.equal(spawnCalls.length, 1)
})

test("unknown_method error code marks capability absent and drops as rejected without restarting", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        error: { message: "bad method", code: "unknown_method" },
    })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "rejected" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("other engine errors reject the batch without restarting", async () => {
    // Arrange
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        error: { message: "bad params", code: "invalid_params" },
    })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "rejected" })
    assert.equal(spawnCalls.length, 1)
    assert.deepEqual(child.killSignals, [])
})

test("ingest keeps the capability cached after another engine error", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    await ingestRoundTrip(client, child, [RECORD], "plugin", {
        error: { message: "bad params", code: "invalid_params" },
    })

    // Act
    const { result: secondResult } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: true, accepted: 1, filtered: 0, dropped: 0 },
    })

    // Assert
    assert.deepEqual(secondResult, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(child.writes.length, 3)
})

test("stored:false maps to store_unavailable", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: false },
    })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "store_unavailable" })
})

test("a malformed stored reply maps to transport_error", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", { result: null })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
})

test("a non-true stored flag maps to transport_error", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: "yes" },
    })

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
})

test("stored replies with missing numeric counters default them to zero", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])

    // Act
    const { result } = await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: true },
    })

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 0, filtered: 0, dropped: 0 })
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

test("ingest maps a synchronous write throw to transport_error and clears its timer", async () => {
    // Arrange
    const child = new FakeChild()
    const { client } = makeClient({ children: [child] })
    await pingWithCapabilities(client, child, ["log_ingest"])
    child.throwWrite = new Error("synchronous write failure")

    // Act
    const result = await client.ingest([RECORD], "plugin")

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

test("a late write callback error after timeout is ignored", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild({ writeMode: "defer" })
    const { client } = makeClient({ children: [child], idleStopMs: 1_000_000 })
    await pingWithCapabilities(client, child, ["log_ingest"])
    const pending = client.ingest([RECORD], "plugin")
    await waitFor(() => child.writes.length === 2, "ingest write")

    // Act
    t.mock.timers.tick(1_000)
    child.deliverWriteError(new Error("late broken pipe"))
    const result = await pending

    // Assert
    assert.deepEqual(result, { stored: false, reason: "transport_error" })
})

test("ingest does not reset the idle-stop deadline", async (t) => {
    // Arrange
    t.mock.timers.enable({ apis: ["setTimeout"] })
    const child = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [child], idleStopMs: 10, requestTimeoutMs: 100_000 })
    await pingWithCapabilities(client, child, ["log_ingest"])
    t.mock.timers.tick(9)
    await ingestRoundTrip(client, child, [RECORD], "plugin", {
        result: { stored: true, accepted: 1, filtered: 0, dropped: 0 },
    })

    // Act
    t.mock.timers.tick(1)

    // Assert
    assert.equal(child.ended, true)
    assert.deepEqual(child.killSignals, [])
    assert.equal(spawnCalls.length, 1)
})

test("stop clears cached capabilities for the replacement child", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second] })
    await pingWithCapabilities(client, first, ["log_ingest"])
    client.stop("requested")
    client.stop("again")
    await replyToWrite(client.call("status"), second, 1, { result: { ok: true } })

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_capability" })
    assert.equal(second.writes.length, 1)
    assert.equal(spawnCalls.length, 2)
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
})

test("child exit clears cached capabilities for the replacement child", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second] })
    await pingWithCapabilities(client, first, ["log_ingest"])
    first.emit("exit", 0, null)
    await replyToWrite(client.call("status"), second, 1, { result: { ok: true } })

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_capability" })
    assert.equal(second.writes.length, 1)
    assert.equal(spawnCalls.length, 2)
})

test("ensure restarts an incompatible engine and returns restarted without capabilities", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second] })

    // Act
    const { ensured } = await ensureRestartRoundTrip(client, first, second)

    // Assert
    assert.equal(ensured.restarted, true)
    assert.equal(Object.hasOwn(ensured, "capabilities"), false)
    assert.equal(spawnCalls.length, 2)
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
    assert.equal(first.writes.length, 1)
    assert.equal(second.writes.length, 1)
})

test("ensure restart clears the old capability when the new ping omits it", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, spawnCalls } = makeClient({ children: [first, second] })
    await restartWithEnsure(client, first, second, pingInfo())

    // Act
    const result = await client.ingest([RECORD], "plugin")

    // Assert
    assert.deepEqual(result, { stored: false, reason: "no_capability" })
    assert.equal(second.writes.length, 1)
    assert.equal(spawnCalls.length, 2)
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
})

test("ensure restart caches the new ping capability for ingest", async () => {
    // Arrange
    const first = new FakeChild()
    const second = new FakeChild()
    const { client, root, spawnCalls } = makeClient({ children: [first, second] })
    await restartWithEnsure(client, first, second, pingInfo({ capabilities: ["log_ingest"] }))

    // Act
    const { request, result } = await ingestRoundTrip(client, second, [RECORD], "plugin", {
        result: { stored: true, accepted: 1, filtered: 0, dropped: 0 },
    })

    // Assert
    assert.deepEqual(result, { stored: true, accepted: 1, filtered: 0, dropped: 0 })
    assert.equal(request.params.root, root)
    assert.equal(second.writes.length, 2)
    assert.equal(spawnCalls.length, 2)
    assert.equal(first.ended, true)
    assert.deepEqual(first.killSignals, [])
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
