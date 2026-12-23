// State-based unit tests (R-0003): PluginLog is the pure bounded producer port;
// a fake clock, timer, and transport exercise queue limits, flush cadence,
// backoff, reserved-lane priority, and drop telemetry without real I/O.
import assert from "node:assert/strict"
import test from "node:test"
import {
    PLUGIN_LOG_BACKOFF_MAX_MS,
    PLUGIN_LOG_BACKOFF_MIN_MS,
    PLUGIN_LOG_BATCH_MAX_RECORDS,
    PLUGIN_LOG_FLUSH_MS,
    PLUGIN_LOG_NORMAL_MAX_BYTES,
    PLUGIN_LOG_NORMAL_MAX_RECORDS,
    PLUGIN_LOG_QUEUE_MAX_BYTES,
    PLUGIN_LOG_QUEUE_MAX_RECORDS,
    PLUGIN_LOG_RECORD_MAX_BYTES,
    PLUGIN_LOG_RESERVED_MAX_BYTES,
    PLUGIN_LOG_RESERVED_MAX_RECORDS,
    PLUGIN_LOG_TOKEN_MAX_LENGTH,
    PluginLog,
    pluginLogToken,
    tracedPort,
    validatePluginLogRecord,
} from "../src/plugin-log.ts"
import type {
    PluginLogClock,
    PluginLogOrigin,
    PluginLogRecord,
    PluginLogTimer,
    PluginLogTransport,
    PluginLogTransportResult,
} from "../src/plugin-log.ts"
import { LOG_INGRESS_DROP_REASONS } from "../src/log-catalog.generated.ts"
import type { LogEventSchema } from "../src/log-catalog.generated.ts"

// Boundary kind (R-0003): state-based unit tests for the pure producer port
// with injected clock, timer, and transport doubles. Each test drives one
// bounded behavior through those ports.

type ScheduledTimer = { readonly at: number; readonly delayMs: number; readonly callback: () => void }

class ManualTimer implements PluginLogTimer {
    now = 0
    private nextHandle = 1
    private readonly timers = new Map<number, ScheduledTimer>()
    readonly delays: number[] = []

    setTimeout(callback: () => void, delayMs: number): unknown {
        const handle = this.nextHandle++
        const delay = Math.max(0, delayMs)
        this.delays.push(delay)
        this.timers.set(handle, { at: this.now + delay, delayMs: delay, callback })
        return handle
    }

    clearTimeout(handle: unknown): void {
        this.timers.delete(handle as number)
    }

    pending(): number {
        return this.timers.size
    }

    async advance(ms: number): Promise<void> {
        const target = this.now + ms
        for (;;) {
            const due = [...this.timers.entries()]
                .filter(([, timer]) => timer.at <= target)
                .sort((a, b) => a[1].at - b[1].at)
            const next = due[0]
            if (!next) break
            const [handle, timer] = next
            this.timers.delete(handle)
            this.now = timer.at
            timer.callback()
            await settle()
        }
        this.now = target
        await settle()
    }
}

async function settle(): Promise<void> {
    for (let index = 0; index < 8; index += 1) await Promise.resolve()
}

type IngestCall = { readonly records: PluginLogRecord[]; readonly origin: PluginLogOrigin; readonly root: string }

function recordingTransport(
    handler: (
        records: readonly PluginLogRecord[],
        origin: PluginLogOrigin,
        root: string,
    ) => PluginLogTransportResult | Promise<PluginLogTransportResult>,
): { transport: PluginLogTransport; calls: IngestCall[] } {
    const calls: IngestCall[] = []
    const transport: PluginLogTransport = {
        ingest(records, origin, root) {
            calls.push({ records: [...records], origin, root })
            return handler(records, origin, root)
        },
    }
    return { transport, calls }
}

function deferred<T>(): { promise: Promise<T>; resolve(value: T): void; reject(error: unknown): void } {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((res, rej) => {
        resolve = res
        reject = rej
    })
    return { promise, resolve, reject }
}

function setup(transport: PluginLogTransport, timer = new ManualTimer()) {
    const clock: PluginLogClock = { now: () => timer.now }
    const log = new PluginLog({ clock, timer, transport })
    return { log, timer }
}

const pluginRecord = (method = "ping"): PluginLogRecord => ({
    event: "plugin.rpc.call",
    attrs: { method },
})

const guiRecord = (): PluginLogRecord => ({ event: "ui.action.invoke", attrs: { action: "claim" } })
const tuiRecord = (): PluginLogRecord => ({ event: "plugin.tick", attrs: { action: "tick" } })
const lifecycleRecord = (): PluginLogRecord => ({
    event: "plugin.engine.lifecycle",
    attrs: { action: "spawn" },
})
const uiErrorRecord = (extra: Partial<PluginLogRecord> = {}): PluginLogRecord => ({
    event: "ui.error",
    attrs: { operation: "open", code: "timeout" },
    ...extra,
})
const droppedRecord = (): PluginLogRecord => ({
    event: "logging.ingress.dropped",
    attrs: { reason: "queue_full", count: 2 },
})

function bigDefaultRecord(): PluginLogRecord {
    return {
        event: "engine.command.dispatch",
        level: "info",
        outcome: "ok",
        dur_us: 999_999,
        corr: "a".repeat(32),
        span: "b".repeat(16),
        parent: "c".repeat(16),
        task: "t".repeat(32),
        session: "s".repeat(64),
        attrs: { method: "m".repeat(64) },
    }
}

function bigReservedRecord(): PluginLogRecord {
    return uiErrorRecord({
        level: "error",
        dur_us: 123,
        corr: "a".repeat(32),
        span: "b".repeat(16),
        parent: "c".repeat(16),
        task: "t".repeat(32),
        session: "s".repeat(64),
        attrs: { operation: "o".repeat(64), code: "c".repeat(64) },
    })
}

function recordBytes(record: PluginLogRecord): number {
    const validated = validatePluginLogRecord(record)
    if (validated === null) throw new Error("expected valid record fixture")
    return validated.bytes
}

async function arrangeBackoffResetFixture() {
    const { transport, calls } = recordingTransport((records) => {
        if (records.some((record) => record.event === "logging.ingress.dropped")) return { stored: true }
        if (records.some((record) => record.event === "plugin.engine.lifecycle")) return { stored: true }
        return { stored: false }
    })
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await log.flush()
    log.enqueue("plugin", lifecycleRecord(), "/repo/alpha")
    return { log, timer, calls }
}

async function arrangeReservedDropBacklog() {
    const first = deferred<PluginLogTransportResult>()
    let call = 0
    const { transport, calls } = recordingTransport((records) => {
        call += 1
        if (call === 1) return first.promise
        if (records.every((record) => record.event === "ui.error")) {
            if (call === 2) return { stored: false, reason: "engine_busy" }
            return { stored: true }
        }
        return { stored: true }
    })
    const { log, timer } = setup(transport)
    log.enqueue("gui", guiRecord(), "/repo/gui")
    const flushing = log.flush()
    for (let index = 0; index < PLUGIN_LOG_RESERVED_MAX_RECORDS; index += 1) {
        log.enqueue("gui", uiErrorRecord(), "/repo/gui")
    }
    first.resolve({ stored: false, reason: "engine_busy" })
    await flushing
    return { log, timer, calls }
}

async function arrangeReservedByteBacklog() {
    const telemetryBytes = recordBytes({
        event: "logging.ingress.dropped",
        attrs: { reason: "engine_busy", count: 1 },
    })
    const filler = bigReservedRecord()
    const fillerBytes = recordBytes(filler)
    const smallFiller: PluginLogRecord = { event: "ui.error", attrs: { operation: "x", code: "x" } }
    const smallBytes = recordBytes(smallFiller)
    const first = deferred<PluginLogTransportResult>()
    let call = 0
    const { transport, calls } = recordingTransport(() => {
        call += 1
        if (call === 1) return first.promise
        return { stored: true }
    })
    const { log, timer } = setup(transport)
    log.enqueue("tui", tuiRecord(), "/repo/tui")
    const flushing = log.flush()
    let reservedBytes = 0
    let queued = 0
    const enqueued: boolean[] = []
    const enqueueReserved = (record: PluginLogRecord, bytes: number): boolean => {
        if (queued >= PLUGIN_LOG_RESERVED_MAX_RECORDS || reservedBytes + bytes > PLUGIN_LOG_RESERVED_MAX_BYTES) {
            return false
        }
        enqueued.push(log.enqueue("tui", record, "/repo/tui"))
        queued += 1
        reservedBytes += bytes
        return true
    }
    while (enqueueReserved(filler, fillerBytes)) {
        // Fill with large reserved records first.
    }
    while (enqueueReserved(smallFiller, smallBytes)) {
        // Top up until the next reserved record would overflow the byte budget.
    }
    first.resolve({ stored: false, reason: "engine_busy" })
    await flushing
    return { log, timer, calls, telemetryBytes, fillerBytes, smallBytes, queued, reservedBytes, enqueued }
}

test("valid catalog records normalize optional fields and bounded attributes", () => {
    // Arrange
    const input = bigDefaultRecord()

    // Act
    const validated = validatePluginLogRecord(input)

    // Assert
    assert.ok(validated)
    assert.equal(validated.record.event, "engine.command.dispatch")
    assert.equal(validated.record.level, "info")
    assert.equal(validated.record.outcome, "ok")
    assert.equal(validated.record.dur_us, 999_999)
    assert.equal(validated.record.corr, "a".repeat(32))
    assert.equal(validated.bytes, JSON.stringify(validated.record).length)
    assert.ok(validated.bytes <= PLUGIN_LOG_RECORD_MAX_BYTES)
    assert.deepEqual(validated.record.attrs, { method: "m".repeat(64) })
})

test("validation rejects shapes outside the closed record and attribute catalog", () => {
    // Arrange
    const inputs: unknown[] = [
        null,
        "record",
        [],
        { event: "plugin.rpc.call", attrs: { method: "ping" }, extra: true },
        { event: "not.a.real.event", attrs: {} },
        { event: "toString", attrs: {} },
        { event: 7, attrs: {} },
        { event: "plugin.rpc.call" },
        { event: "plugin.rpc.call", attrs: null },
        { event: "plugin.rpc.call", attrs: [] },
        { event: "plugin.rpc.call", attrs: { method: "ping", unknown: "x" } },
        { event: "plugin.rpc.call", attrs: { method: "ping", origin: "plugin" } },
    ]

    // Act
    const results = inputs.map((input) => validatePluginLogRecord(input))

    // Assert
    assert.deepEqual(
        results,
        inputs.map(() => null),
    )
})

test("validation enforces closed field kinds, ranges, and patterns", () => {
    // Arrange
    const invalid: unknown[] = [
        { event: "logging.pipeline.flush", attrs: { count: "3" } },
        { event: "logging.pipeline.flush", attrs: { count: 1.5 } },
        { event: "logging.pipeline.flush", attrs: { count: -1 } },
        { event: "plugin.engine.lifecycle", attrs: { action: "free text" } },
        { event: "plugin.rpc.call", attrs: { method: "UPPER" } },
        { event: "plugin.rpc.call", attrs: { method: "a".repeat(65) } },
        { event: "plugin.rpc.call", attrs: { method: "" } },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, level: "verbose" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, level: 1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, outcome: "unknown" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, outcome: 1 },
        { event: "engine.command.dispatch", attrs: { method: "ping" }, outcome: "approved" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, dur_us: -1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, dur_us: 1.2 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, dur_us: "1" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, corr: "0".repeat(32) },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, corr: "g".repeat(32) },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, corr: 1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, span: "0".repeat(16) },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, span: "xyz" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, span: 1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, parent: "0".repeat(16) },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, parent: "xyz" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, parent: 1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, task: "bad task" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, task: 1 },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, session: "bad/session" },
        { event: "plugin.rpc.call", attrs: { method: "ping" }, session: 1 },
    ]

    // Act
    const results = invalid.map((input) => validatePluginLogRecord(input))

    // Assert
    assert.deepEqual(
        results,
        invalid.map(() => null),
    )
})

test("validation accepts every optional field and catalog outcome on conforming records", () => {
    // Arrange
    const input = {
        event: "engine.command.dispatch",
        level: "debug",
        outcome: "denied",
        dur_us: 0,
        corr: "f".repeat(32),
        span: "1".repeat(16),
        parent: "2".repeat(16),
        task: "T-1.a_b",
        session: "sess:1-2_3",
        attrs: { method: "fleet.status" },
    }

    // Act
    const validated = validatePluginLogRecord(input)

    // Assert
    assert.ok(validated)
    assert.equal(validated.record.outcome, "denied")
    assert.equal(validated.record.dur_us, 0)
    assert.equal(validated.record.task, "T-1.a_b")
    assert.equal(validated.record.session, "sess:1-2_3")
})

test("validation supports synthetic catalog kinds and enforces record byte budget", () => {
    // Arrange
    const fields = [
        { name: "flag", kind: "boolean" as const },
        { name: "openNumber", kind: "number" as const },
        { name: "minOnly", kind: "number" as const, minimum: 0 },
        { name: "maxOnly", kind: "number" as const, maximum: 5 },
        { name: "bounded", kind: "number" as const, minimum: 1, maximum: 2 },
        { name: "missingText", kind: "text" as const },
        { name: "choice", kind: "text" as const, allowedValues: ["yes"] },
        { name: "short", kind: "token" as const, maxLength: 3 },
        { name: "defaultToken", kind: "token" as const },
        { name: "mystery", kind: "unknown" as unknown as LogEventSchema["fields"][number]["kind"] },
    ]
    const synthetic: LogEventSchema = {
        code: "test.synthetic",
        defaultLevel: "info",
        subsystem: "test",
        allowedErrors: [],
        outcomes: ["ok"],
        fields,
    }
    const events = { "test.synthetic": synthetic }
    const wideFields = Array.from({ length: 40 }, (_, index) => ({
        name: `field${index}`,
        kind: "token" as const,
        maxLength: 64,
    }))
    const wide: LogEventSchema = { ...synthetic, code: "test.wide", outcomes: [], fields: wideFields }
    const wideEvents = { "test.wide": wide }
    const compactFields = wideFields.slice(0, 5)
    const compact: LogEventSchema = { ...synthetic, code: "test.compact", outcomes: [], fields: compactFields }
    const compactEvents = { "test.compact": compact }
    const validInputs: unknown[] = [
        {
            event: "test.synthetic",
            outcome: "ok",
            attrs: {
                flag: true,
                openNumber: -3,
                minOnly: 0,
                maxOnly: 5,
                bounded: 2,
                choice: "yes",
                short: "abc",
                defaultToken: "a".repeat(64),
            },
        },
        { event: "test.synthetic", outcome: "ok", attrs: { flag: false, bounded: 1 } },
        {
            event: "test.compact",
            attrs: Object.fromEntries(compactFields.map((field) => [field.name, "x".repeat(64)])),
        },
    ]
    const invalidInputs: unknown[] = [
        { event: "test.synthetic", attrs: { flag: "true" } },
        { event: "test.synthetic", attrs: { openNumber: 1.2 } },
        { event: "test.synthetic", attrs: { minOnly: -1 } },
        { event: "test.synthetic", attrs: { maxOnly: 6 } },
        { event: "test.synthetic", attrs: { bounded: 0 } },
        { event: "test.synthetic", attrs: { bounded: 3 } },
        { event: "test.synthetic", attrs: { missingText: "yes" } },
        { event: "test.synthetic", attrs: { choice: "no" } },
        { event: "test.synthetic", attrs: { short: "abcd" } },
        { event: "test.synthetic", attrs: { mystery: "x" } },
        { event: "test.synthetic", outcome: "denied", attrs: {} },
    ]

    // Act
    const validResults = [
        validatePluginLogRecord(validInputs[0], events),
        validatePluginLogRecord(validInputs[1], events),
        validatePluginLogRecord(validInputs[2], compactEvents),
        validatePluginLogRecord(
            {
                event: "test.wide",
                attrs: Object.fromEntries(wideFields.map((field) => [field.name, "x".repeat(64)])),
            },
            wideEvents,
        ),
    ]
    const invalidResults = invalidInputs.map((input) => validatePluginLogRecord(input, events))

    // Assert
    assert.ok(validResults[0])
    assert.ok(validResults[1])
    assert.ok(validResults[2])
    assert.equal(validResults[3], null)
    assert.deepEqual(
        invalidResults,
        invalidResults.map(() => null),
    )
})

test("enqueue stores a valid catalog record and counts it as accepted", () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)

    // Act
    const accepted = log.enqueue("plugin", pluginRecord(), "/repo/a")

    // Assert
    assert.equal(accepted, true)
    assert.equal(log.stats().accepted, 1)
    assert.equal(log.stats().queued, 1)
    assert.equal(calls.length, 0)
    assert.equal(timer.delays[0], PLUGIN_LOG_FLUSH_MS)
})

test("enqueue rejects an invalid catalog record and counts it as rejected", () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)

    // Act
    const invalid = log.enqueue("plugin", { event: "free.text", attrs: { message: "hello" } }, "/repo/a")

    // Assert
    assert.equal(invalid, false)
    assert.equal(log.stats().accepted, 0)
    assert.equal(log.stats().dropped, 1)
    assert.equal(log.stats().droppedByReason.rejected, 1)
    assert.equal(calls.length, 0)
    assert.equal(timer.pending(), 1)
    assert.equal(timer.delays[0], PLUGIN_LOG_FLUSH_MS)
})

test("enqueue catches throwing record proxies and never blocks callers", () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)
    const hostile = new Proxy(
        {},
        {
            ownKeys() {
                throw new Error("hostile record")
            },
        },
    )

    // Act
    const accepted = log.enqueue("gui", hostile)

    // Assert
    assert.equal(accepted, false)
    assert.equal(calls.length, 0)
    assert.equal(log.stats().droppedByReason.rejected, 1)
})

test("normal queue enforces its 224 record bound and drops overflow as queue_full", () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    const enqueued = Array.from({ length: PLUGIN_LOG_NORMAL_MAX_RECORDS }, () =>
        log.enqueue("plugin", pluginRecord(), "/repo/a"),
    )

    // Act
    const overflow = log.enqueue("plugin", pluginRecord(), "/repo/a")

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.equal(overflow, false)
    assert.equal(log.stats().queued, PLUGIN_LOG_NORMAL_MAX_RECORDS + 1)
    assert.equal(log.stats().accepted, PLUGIN_LOG_NORMAL_MAX_RECORDS)
    assert.equal(log.stats().droppedByReason.queue_full, 1)
    assert.equal(calls.length, 0)
    assert.equal(timer.delays.at(-1), 0)
})

test("normal queue enforces its 56 KiB byte bound before the record bound", () => {
    // Arrange
    const { transport } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    const big = bigDefaultRecord()
    const bytes = recordBytes(big)
    const summaryBytes = recordBytes({
        event: "logging.ingress.dropped",
        attrs: { reason: "queue_full", count: 1 },
    })
    const capacity = Math.min(PLUGIN_LOG_NORMAL_MAX_RECORDS, Math.floor(PLUGIN_LOG_NORMAL_MAX_BYTES / bytes))
    const enqueued = Array.from({ length: capacity }, () => log.enqueue("plugin", big, "/repo/a"))

    // Act
    const overflow = log.enqueue("plugin", big, "/repo/a")

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.equal(overflow, false)
    assert.ok(capacity < PLUGIN_LOG_NORMAL_MAX_RECORDS)
    assert.equal(log.stats().queued, capacity + 1)
    assert.equal(log.stats().queuedBytes, capacity * bytes + summaryBytes)
    assert.ok(capacity * bytes <= PLUGIN_LOG_NORMAL_MAX_BYTES)
    assert.ok(capacity * bytes + bytes > PLUGIN_LOG_NORMAL_MAX_BYTES)
    assert.equal(log.stats().droppedByReason.queue_full, 1)
    assert.equal(timer.pending(), 1)
})

test("reserved lane holds error and telemetry records within its own 32 record budget", () => {
    // Arrange
    const { transport } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)
    const normal = Array.from({ length: PLUGIN_LOG_NORMAL_MAX_RECORDS }, () =>
        log.enqueue("plugin", pluginRecord(), "/repo/a"),
    )
    const reservedRecords: PluginLogRecord[] = [
        uiErrorRecord(),
        droppedRecord(),
        { ...pluginRecord(), level: "error" },
        { ...pluginRecord(), level: "fatal" },
    ]
    const reserved = reservedRecords.map((record) => log.enqueue("plugin", record, "/repo/a"))
    const remaining = PLUGIN_LOG_RESERVED_MAX_RECORDS - reservedRecords.length
    const padding = Array.from({ length: remaining }, () => log.enqueue("gui", uiErrorRecord(), "/repo/a"))

    // Act
    const overflow = log.enqueue("tui", uiErrorRecord(), "/repo/a")

    // Assert
    assert.equal(
        normal.every((accepted) => accepted),
        true,
    )
    assert.equal(
        reserved.every((accepted) => accepted),
        true,
    )
    assert.equal(
        padding.every((accepted) => accepted),
        true,
    )
    assert.equal(overflow, false)
    assert.equal(log.stats().queued, PLUGIN_LOG_QUEUE_MAX_RECORDS)
    assert.ok(log.stats().queuedBytes <= PLUGIN_LOG_QUEUE_MAX_BYTES)
    assert.equal(log.stats().droppedByReason.queue_full, 1)
})

test("reserved lane enforces its 8 KiB byte budget independently", () => {
    // Arrange
    const { transport } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)
    const big = bigReservedRecord()
    const bytes = recordBytes(big)
    const summaryBytes = recordBytes({
        event: "logging.ingress.dropped",
        attrs: { reason: "queue_full", count: 1 },
    })
    const capacity = Math.min(PLUGIN_LOG_RESERVED_MAX_RECORDS, Math.floor(PLUGIN_LOG_RESERVED_MAX_BYTES / bytes))
    const enqueued = Array.from({ length: capacity }, () => log.enqueue("gui", big, "/repo/a"))

    // Act
    const overflow = log.enqueue("gui", big, "/repo/a")

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.equal(overflow, false)
    assert.ok(capacity < PLUGIN_LOG_RESERVED_MAX_RECORDS)
    assert.equal(log.stats().queued, capacity + 1)
    assert.equal(log.stats().queuedBytes, capacity * bytes + summaryBytes)
    assert.ok(log.stats().queuedBytes <= PLUGIN_LOG_RESERVED_MAX_BYTES)
    assert.ok(capacity * bytes + bytes > PLUGIN_LOG_RESERVED_MAX_BYTES)
    assert.equal(log.stats().droppedByReason.queue_full, 1)
})

test("enqueue schedules a 25 ms flush timer and batches records at that cadence", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await timer.advance(PLUGIN_LOG_FLUSH_MS - 1)

    // Act
    await timer.advance(1)

    // Assert
    assert.equal(calls.length, 1)
    assert.equal(calls[0].origin, "plugin")
    assert.equal(calls[0].root, "/repo/alpha")
    assert.deepEqual(calls[0].records, [pluginRecord()])
    assert.equal(log.stats().queued, 0)
    assert.equal(log.stats().inFlight, false)
})

test("enqueue flushes at 64 records immediately and coalesces later arrivals into the timer", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    const enqueued = Array.from({ length: PLUGIN_LOG_BATCH_MAX_RECORDS }, () =>
        log.enqueue("plugin", pluginRecord(), "/repo/alpha"),
    )

    // Act
    await timer.advance(0)

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.equal(calls.length, 1)
    assert.equal(calls[0].root, "/repo/alpha")
    assert.equal(calls[0].records.length, PLUGIN_LOG_BATCH_MAX_RECORDS)
    assert.equal(timer.delays.at(-1), 0)
})

test("one batch stays in flight while later records queue and a second flush waits", async (t) => {
    // Arrange
    const gate = deferred<PluginLogTransportResult>()
    const { transport, calls } = recordingTransport(() => gate.promise)
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await timer.advance(PLUGIN_LOG_FLUSH_MS)
    log.enqueue("plugin", lifecycleRecord(), "/repo/alpha")
    const waiting: { promise?: Promise<void> } = {}
    t.after(async () => {
        gate.resolve({ stored: true })
        await waiting.promise
        await timer.advance(PLUGIN_LOG_FLUSH_MS)
    })

    // Act
    waiting.promise = log.flush()
    await settle()

    // Assert
    assert.equal(calls.length, 1)
    assert.equal(log.stats().inFlight, true)
    assert.equal(log.stats().queued, 1)
    assert.equal(timer.pending(), 0)
})

test("a waiting flush drains queued records after the in-flight batch settles", async () => {
    // Arrange
    const gate = deferred<PluginLogTransportResult>()
    const { transport, calls } = recordingTransport(() => gate.promise)
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await timer.advance(PLUGIN_LOG_FLUSH_MS)
    log.enqueue("plugin", lifecycleRecord(), "/repo/alpha")
    const waiting = log.flush()
    await settle()

    // Act
    gate.resolve({ stored: true })
    await waiting
    await timer.advance(PLUGIN_LOG_FLUSH_MS)

    // Assert
    assert.equal(calls.length, 2)
    assert.deepEqual(calls[1].records, [lifecycleRecord()])
    assert.equal(log.stats().queued, 0)
    assert.equal(log.stats().inFlight, false)
})

test("completing a batch with 64 more queued schedules the next flush immediately", async () => {
    // Arrange
    const gate = deferred<PluginLogTransportResult>()
    let call = 0
    const { transport, calls } = recordingTransport(() => {
        call += 1
        return call === 1 ? gate.promise : { stored: true }
    })
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    const first = log.flush()
    const enqueued = Array.from({ length: PLUGIN_LOG_BATCH_MAX_RECORDS }, () =>
        log.enqueue("plugin", pluginRecord(), "/repo/alpha"),
    )

    // Act
    gate.resolve({ stored: true })
    await first
    await timer.advance(0)

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.ok(timer.delays.includes(0))
    assert.equal(calls.length, 2)
    assert.equal(calls[1].records.length, PLUGIN_LOG_BATCH_MAX_RECORDS)
    assert.equal(log.stats().queued, 0)
})

test("manual flush on an empty queue is a no-op", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)

    // Act
    await log.flush()

    // Assert
    assert.equal(calls.length, 0)
    assert.equal(log.stats().queued, 0)
})

test("manual flush prioritizes the reserved lane while preserving origin batch order", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)
    log.enqueue("plugin", pluginRecord("one"), "/repo/alpha")
    log.enqueue("gui", guiRecord(), "/repo/alpha")
    log.enqueue("plugin", pluginRecord("two"), "/repo/alpha")
    log.enqueue("tui", uiErrorRecord(), "/repo/alpha")

    // Act
    await log.flush()

    // Assert
    assert.equal(calls.length, 1)
    assert.equal(calls[0].origin, "tui")
    assert.equal(calls[0].root, "/repo/alpha")
    assert.deepEqual(calls[0].records, [uiErrorRecord()])
    assert.equal(log.stats().queued, 3)
    assert.equal(log.stats().inFlight, false)
})

test("timer cadence drains remaining origin groups one batch at a time", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord("one"), "/repo/alpha")
    log.enqueue("gui", guiRecord(), "/repo/alpha")
    log.enqueue("plugin", pluginRecord("two"), "/repo/alpha")
    log.enqueue("tui", uiErrorRecord(), "/repo/alpha")
    await log.flush()

    // Act
    await timer.advance(PLUGIN_LOG_FLUSH_MS * 3)

    // Assert
    assert.deepEqual(
        calls.map((call) => call.origin),
        ["tui", "plugin", "gui", "plugin"],
    )
    assert.deepEqual(calls[1].records, [pluginRecord("one")])
    assert.deepEqual(calls[2].records, [guiRecord()])
    assert.deepEqual(calls[3].records, [pluginRecord("two")])
    assert.equal(log.stats().queued, 0)
})

test("batches split by target root even within one origin", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true }))
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord("one"), "/repo/alpha")
    log.enqueue("plugin", pluginRecord("other"), "/repo/beta")
    log.enqueue("plugin", pluginRecord("three"), "/repo/alpha")

    // Act
    await log.flush()
    await timer.advance(PLUGIN_LOG_FLUSH_MS * 2)

    // Assert
    assert.deepEqual(
        calls.map((call) => call.root),
        ["/repo/alpha", "/repo/beta", "/repo/alpha"],
    )
    assert.deepEqual(calls[0].records, [pluginRecord("one")])
    assert.deepEqual(calls[1].records, [pluginRecord("other")])
    assert.deepEqual(calls[2].records, [pluginRecord("three")])
    assert.equal(log.stats().queued, 0)
})

test("enqueue while a batch is in flight keeps accepting without invoking transport", async (t) => {
    // Arrange
    const gate = deferred<PluginLogTransportResult>()
    const { transport, calls } = recordingTransport(() => gate.promise)
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await timer.advance(PLUGIN_LOG_FLUSH_MS)
    t.after(async () => {
        gate.resolve({ stored: true })
        await settle()
    })

    // Act
    const accepted = log.enqueue("plugin", lifecycleRecord(), "/repo/alpha")

    // Assert
    assert.equal(accepted, true)
    assert.equal(calls.length, 1)
    assert.equal(log.stats().queued, 1)
    assert.equal(log.stats().inFlight, true)
})

for (const reason of ["no_engine", "no_capability", "engine_busy", "rejected"] as const) {
    test(`stored:false ${reason} drops the batch, counts it, and surfaces one telemetry summary`, async () => {
        // Arrange
        const { transport, calls } = recordingTransport((records) => {
            if (records[0]?.event === "logging.ingress.dropped") return { stored: true }
            return { stored: false, reason }
        })
        const { log, timer } = setup(transport)
        const accepted = log.enqueue("gui", guiRecord(), "/repo/gui")
        await log.flush()

        // Act
        await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

        // Assert
        assert.equal(accepted, true)
        assert.equal(log.stats().droppedByReason[reason], 1)
        assert.equal(log.stats().dropped, 1)
        assert.equal(calls.length, 2)
        assert.equal(calls[1].origin, "gui")
        assert.equal(calls[1].root, "/repo/gui")
        assert.deepEqual(calls[1].records, [{ event: "logging.ingress.dropped", attrs: { reason, count: 1 } }])
        assert.equal(log.stats().queued, 0)
    })
}

test("a synchronous transport throw drops the batch as transport_error and reports it", async () => {
    // Arrange
    let attempt = 0
    const { transport, calls } = recordingTransport(() => {
        attempt += 1
        if (attempt === 1) throw new Error("pipe closed")
        return { stored: true }
    })
    const { log, timer } = setup(transport)
    const accepted = log.enqueue("tui", tuiRecord(), "/repo/tui")

    // Act
    await log.flush()
    await timer.advance(PLUGIN_LOG_FLUSH_MS)

    // Assert
    assert.equal(accepted, true)
    assert.equal(log.stats().droppedByReason.transport_error, 1)
    assert.equal(log.stats().dropped, 1)
    assert.equal(calls.length, 2)
    assert.equal(calls[1].origin, "tui")
    assert.equal(calls[1].root, "/repo/tui")
    assert.deepEqual(calls[1].records, [
        { event: "logging.ingress.dropped", attrs: { reason: "transport_error", count: 1 } },
    ])
})

test("an asynchronous transport rejection drops the batch as transport_error and reports it", async () => {
    // Arrange
    let attempt = 0
    const { transport, calls } = recordingTransport(() => {
        attempt += 1
        if (attempt === 1) return Promise.reject(new Error("async failure"))
        return Promise.resolve({ stored: true })
    })
    const { log, timer } = setup(transport)
    const accepted = log.enqueue("tui", tuiRecord(), "/repo/tui")

    // Act
    await log.flush()
    await timer.advance(PLUGIN_LOG_FLUSH_MS)

    // Assert
    assert.equal(accepted, true)
    assert.equal(log.stats().droppedByReason.transport_error, 1)
    assert.equal(log.stats().dropped, 1)
    assert.equal(calls.length, 2)
    assert.equal(calls[1].origin, "tui")
    assert.equal(calls[1].root, "/repo/tui")
    assert.deepEqual(calls[1].records, [
        { event: "logging.ingress.dropped", attrs: { reason: "transport_error", count: 1 } },
    ])
})

test("stored:true counts engine-rejected records as rejected when dropped is positive", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true, dropped: 2 }))
    const { log } = setup(transport)
    const enqueued = [
        log.enqueue("plugin", pluginRecord(), "/repo/alpha"),
        log.enqueue("plugin", pluginRecord(), "/repo/alpha"),
        log.enqueue("plugin", pluginRecord(), "/repo/alpha"),
    ]

    // Act
    await log.flush()

    // Assert
    assert.equal(
        enqueued.every((accepted) => accepted),
        true,
    )
    assert.equal(calls.length, 1)
    assert.equal(log.stats().droppedByReason.rejected, 2)
    assert.equal(log.stats().dropped, 2)
    assert.equal(log.stats().queued, 1)
})

test("stored:true does not count rejected records when dropped is zero", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: true, dropped: 0 }))
    const { log } = setup(transport)
    const accepted = log.enqueue("plugin", pluginRecord(), "/repo/alpha")

    // Act
    await log.flush()

    // Assert
    assert.equal(accepted, true)
    assert.equal(calls.length, 1)
    assert.equal(log.stats().droppedByReason.rejected, 0)
    assert.equal(log.stats().dropped, 0)
    assert.equal(log.stats().queued, 0)
})

test("stored:false without an explicit reason starts 1 s backoff and counts store_unavailable", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: false }))
    const { log, timer } = setup(transport)
    const accepted = log.enqueue("plugin", pluginRecord(), "/repo/alpha")

    // Act
    await log.flush()

    // Assert
    assert.equal(accepted, true)
    assert.equal(calls.length, 1)
    assert.equal(log.stats().droppedByReason.store_unavailable, 1)
    assert.equal(log.stats().dropped, 1)
    assert.equal(log.stats().queued, 1)
    assert.equal(timer.delays.at(-1), PLUGIN_LOG_BACKOFF_MIN_MS)
})

test("repeated stored:false failures double backoff from 1 s and cap it at 60 s", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: false }))
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await log.flush()
    const initialDelay = timer.delays.at(-1)
    const delays: Array<number | undefined> = []

    // Act
    for (let step = 0; step < 7; step += 1) {
        await timer.advance(timer.delays.at(-1) ?? 0)
        if (log.stats().queued === 0) log.enqueue("plugin", pluginRecord(), "/repo/alpha")
        delays.push(timer.delays.at(-1))
    }

    // Assert
    assert.equal(initialDelay, PLUGIN_LOG_BACKOFF_MIN_MS)
    assert.deepEqual(delays, [2000, 4000, 8000, 16000, 32000, 60000, 60000])
    assert.equal(delays.at(-1), PLUGIN_LOG_BACKOFF_MAX_MS)
    assert.ok(calls.length >= 8)
    assert.equal(log.stats().droppedByReason.store_unavailable, 4)
})

test("a successful batch resets backoff for queued records", async () => {
    // Arrange
    const { log, timer, calls } = await arrangeBackoffResetFixture()

    // Act
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Assert
    assert.equal(calls.length, 2)
    assert.equal(calls[1].records[0]?.event, "logging.ingress.dropped")
    assert.equal(log.stats().droppedByReason.store_unavailable, 1)
    assert.equal(log.stats().queued, 1)
    assert.equal(timer.delays.at(-1), PLUGIN_LOG_FLUSH_MS)
})

test("queued records flush at the normal cadence after backoff resets", async () => {
    // Arrange
    const { log, timer, calls } = await arrangeBackoffResetFixture()
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Act
    await timer.advance(PLUGIN_LOG_FLUSH_MS)

    // Assert
    assert.equal(calls.length, 3)
    assert.deepEqual(calls[2].records, [lifecycleRecord()])
    assert.equal(log.stats().droppedByReason.store_unavailable, 1)
    assert.equal(log.stats().queued, 0)
})

test("flush during backoff reschedules instead of sending and backoff drops are surfaced later", async () => {
    // Arrange
    const { transport, calls } = recordingTransport(() => ({ stored: false }))
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")
    await log.flush()
    const callsAfterFailure = calls.length
    log.enqueue("plugin", pluginRecord(), "/repo/alpha")

    // Act
    await log.flush()

    // Assert
    assert.equal(calls.length, callsAfterFailure)
    assert.equal(timer.pending(), 1)
    assert.equal(timer.delays.at(-1), PLUGIN_LOG_BACKOFF_MIN_MS)
    assert.equal(log.stats().queued, 2)
})

test("drop summaries are deferred while the reserved lane is full and merge matching drops", async () => {
    // Arrange
    const { log, timer, calls } = await arrangeReservedDropBacklog()

    // Act
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Assert
    assert.equal(calls.length, 2)
    assert.equal(
        calls[1].records.every((record) => record.event === "ui.error"),
        true,
    )
    assert.equal(log.stats().droppedByReason.engine_busy, 1 + PLUGIN_LOG_RESERVED_MAX_RECORDS)
    assert.equal(log.stats().queued, 1)
    assert.equal(timer.delays.at(-1), PLUGIN_LOG_BACKOFF_MIN_MS * 2)
    assert.equal(
        calls.flatMap((entry) => entry.records).some((record) => record.event === "logging.ingress.dropped"),
        false,
    )
})

test("deferred drop summary delivers the merged count after backoff expires", async () => {
    // Arrange
    const { log, timer, calls } = await arrangeReservedDropBacklog()
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Act
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS * 2)

    // Assert
    assert.equal(calls.length, 3)
    assert.equal(calls[2].origin, "gui")
    assert.equal(calls[2].root, "/repo/gui")
    assert.deepEqual(calls[2].records, [
        {
            event: "logging.ingress.dropped",
            attrs: { reason: "engine_busy", count: 1 + PLUGIN_LOG_RESERVED_MAX_RECORDS },
        },
    ])
    assert.equal(log.stats().queued, 0)
    assert.equal(log.stats().droppedByReason.engine_busy, 1 + PLUGIN_LOG_RESERVED_MAX_RECORDS)
})

test("drop summary materialization waits while the reserved byte budget is full", async () => {
    // Arrange
    const fixture = await arrangeReservedByteBacklog()

    // Act
    await fixture.timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Assert
    assert.equal(
        fixture.enqueued.every((accepted) => accepted),
        true,
    )
    assert.ok(fixture.smallBytes <= fixture.telemetryBytes)
    assert.ok(fixture.queued < PLUGIN_LOG_RESERVED_MAX_RECORDS)
    assert.ok(fixture.reservedBytes <= PLUGIN_LOG_RESERVED_MAX_BYTES)
    assert.ok(fixture.reservedBytes + fixture.telemetryBytes > PLUGIN_LOG_RESERVED_MAX_BYTES)
    assert.equal(fixture.calls.length, 2)
    assert.equal(fixture.log.stats().droppedByReason.engine_busy, 1)
    assert.equal(fixture.log.stats().queued, 1)
    assert.equal(fixture.timer.delays.at(-1), PLUGIN_LOG_FLUSH_MS)
})

test("drop summary delivers once reserved byte space is released", async () => {
    // Arrange
    const fixture = await arrangeReservedByteBacklog()
    await fixture.timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Act
    await fixture.timer.advance(PLUGIN_LOG_FLUSH_MS)

    // Assert
    assert.equal(fixture.calls.length, 3)
    assert.equal(fixture.calls[2].origin, "tui")
    assert.equal(fixture.calls[2].root, "/repo/tui")
    assert.deepEqual(fixture.calls[2].records, [
        { event: "logging.ingress.dropped", attrs: { reason: "engine_busy", count: 1 } },
    ])
    assert.equal(fixture.log.stats().queued, 0)
})

test("telemetry-only transport failures do not recursively create drop summaries", async () => {
    // Arrange
    const { transport, calls } = recordingTransport((records) => {
        if (records[0]?.event === "logging.ingress.dropped") return { stored: true, dropped: 5 }
        return { stored: false, reason: "rejected" }
    })
    const { log, timer } = setup(transport)
    log.enqueue("plugin", pluginRecord())
    await log.flush()
    const before = log.stats().dropped

    // Act
    await timer.advance(PLUGIN_LOG_BACKOFF_MIN_MS)

    // Assert
    assert.equal(log.stats().dropped, before)
    assert.equal(calls.length, 2)
    assert.equal(calls[1].records[0]?.event, "logging.ingress.dropped")
    assert.equal(log.stats().queued, 0)
})

test("stats expose all closed drop reasons initialized to zero", () => {
    // Arrange
    const { transport } = recordingTransport(() => ({ stored: true }))
    const { log } = setup(transport)

    // Act
    const stats = log.stats()

    // Assert
    assert.deepEqual(Object.keys(stats.droppedByReason).sort(), [...LOG_INGRESS_DROP_REASONS].sort())
    assert.deepEqual(
        Object.values(stats.droppedByReason),
        LOG_INGRESS_DROP_REASONS.map(() => 0),
    )
})

// Boundary kind (R-0003): state-based unit tests for the pure boundary token
// normalizer and traced-port decorator helpers.

test("pluginLogToken normalizes punctuation and case to a closed catalog token", () => {
    // Arrange
    const raw = "  Weird/Method!  "
    const expected = "weird_method_"

    // Act
    const token = pluginLogToken(raw, "unknown")

    // Assert
    assert.equal(token, expected)
})

test("pluginLogToken keeps a stamped version loggable and distinguishable", () => {
    // Arrange
    const clean = "0.8.23+abc1234"
    const dirty = "0.8.23+abc1234-dirty"

    // Act
    const tokens = [pluginLogToken(clean, "unknown"), pluginLogToken(dirty, "unknown")]

    // Assert
    assert.deepEqual(tokens, ["0.8.23_abc1234", "0.8.23_abc1234-dirty"])
})

test("pluginLogToken truncates long labels to the closed token limit", () => {
    // Arrange
    const raw = "A".repeat(PLUGIN_LOG_TOKEN_MAX_LENGTH + 10)

    // Act
    const token = pluginLogToken(raw, "unknown")

    // Assert
    assert.equal(token.length, PLUGIN_LOG_TOKEN_MAX_LENGTH)
    assert.equal(token, "a".repeat(PLUGIN_LOG_TOKEN_MAX_LENGTH))
})

test("pluginLogToken uses the fallback when normalization leaves no token", () => {
    // Arrange
    const raw = "///"

    // Act
    const token = pluginLogToken(raw, "unknown")

    // Assert
    assert.equal(token, "unknown")
})

test("tracedPort emits one trace port record before delegating static methods without mutating the target", () => {
    // Arrange
    class SamplePort {
        readonly events: string[] = []
        readonly count = 0
        ping(suffix: string): string {
            this.events.push(`delegate:${suffix}`)
            return `pong:${suffix}`
        }
    }
    const target = new SamplePort()
    const records: PluginLogRecord[] = []
    const originalPing = target.ping
    const wrapped = tracedPort(
        target,
        { ping: "ping", count: "count", missing: "missing" },
        {
            port: " Engine ",
            trace: (record) => {
                records.push(record)
                target.events.push(`trace:${record.attrs.port}/${record.attrs.method}`)
            },
        },
    )

    // Act
    const result = wrapped.ping("now")

    // Assert
    assert.equal(result, "pong:now")
    assert.deepEqual(target.events, ["trace:engine/ping", "delegate:now"])
    assert.deepEqual(records, [
        { event: "plugin.port.call", level: "trace", attrs: { port: "engine", method: "ping" } },
    ])
    assert.notEqual(validatePluginLogRecord(records[0]), null)
    assert.notEqual(wrapped, target)
    assert.equal(target.ping, originalPing)
    assert.equal(Object.hasOwn(target, "ping"), false)
    assert.equal(Object.hasOwn(wrapped, "ping"), true)
    assert.deepEqual(Object.keys(target), ["events", "count"])
    assert.equal(wrapped.count, 0)
    assert.equal("missing" in wrapped, false)
})

test("tracedPort resolves a dynamic method label from call arguments", async () => {
    // Arrange
    const target = {
        async call(method: string): Promise<string> {
            return `called:${method}`
        },
    }
    const records: PluginLogRecord[] = []
    const wrapped = tracedPort(
        target,
        { call: (args) => String(args[0]) },
        {
            port: "engine",
            trace: (record) => records.push(record),
        },
    )

    // Act
    const result = await wrapped.call(" Board/List ")

    // Assert
    assert.equal(result, "called: Board/List ")
    assert.deepEqual(records, [
        { event: "plugin.port.call", level: "trace", attrs: { port: "engine", method: "board_list" } },
    ])
})

function thrownMessage(run: () => unknown): string {
    try {
        run()
        return "resolved"
    } catch (error) {
        return error instanceof Error ? error.message : String(error)
    }
}

test("tracedPort preserves thrown errors after emitting the trace record", () => {
    // Arrange
    const target = {
        fail(): string {
            throw new Error("port failure")
        },
    }
    const records: PluginLogRecord[] = []
    const wrapped = tracedPort(
        target,
        { fail: "///" },
        {
            port: "engine",
            trace: (record) => records.push(record),
        },
    )

    // Act
    const failure = thrownMessage(() => wrapped.fail())

    // Assert
    assert.equal(failure, "port failure")
    assert.deepEqual(records, [
        { event: "plugin.port.call", level: "trace", attrs: { port: "engine", method: "unknown" } },
    ])
})
