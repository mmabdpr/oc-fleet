import { LOG_EVENTS, LOG_INGRESS_DROP_REASONS, LOG_LEVELS, LOG_OUTCOMES } from "./log-catalog.generated.ts"
import type {
    LogEventSchema,
    LogFieldSchema,
    LogIngressDropReason,
    LogLevel,
    LogOrigin,
    LogOutcome,
} from "./log-catalog.generated.ts"

export const PLUGIN_LOG_QUEUE_MAX_RECORDS = 256
export const PLUGIN_LOG_QUEUE_MAX_BYTES = 64 * 1024
export const PLUGIN_LOG_NORMAL_MAX_RECORDS = 224
export const PLUGIN_LOG_NORMAL_MAX_BYTES = 56 * 1024
export const PLUGIN_LOG_RESERVED_MAX_RECORDS = 32
export const PLUGIN_LOG_RESERVED_MAX_BYTES = 8 * 1024
export const PLUGIN_LOG_BATCH_MAX_RECORDS = 64
export const PLUGIN_LOG_FLUSH_MS = 25
export const PLUGIN_LOG_BACKOFF_MIN_MS = 1000
export const PLUGIN_LOG_BACKOFF_MAX_MS = 60000
export const PLUGIN_LOG_RECORD_MAX_BYTES = 2048
export const PLUGIN_LOG_TOKEN_MAX_LENGTH = 64

export type PluginLogOrigin = LogOrigin
export type PluginLogDropReason = LogIngressDropReason

export interface PluginLogRecord {
    event: string
    level?: LogLevel
    outcome?: LogOutcome
    dur_us?: number
    corr?: string
    span?: string
    parent?: string
    task?: string
    session?: string
    attrs: Record<string, string | number | boolean>
}

export interface ValidatedPluginLogRecord {
    readonly record: PluginLogRecord
    readonly bytes: number
}

export type TracedPortMethod = string | ((args: readonly unknown[]) => string)

export interface TracedPortOptions {
    readonly port: string
    readonly trace: (record: PluginLogRecord) => void
}

/** Normalize an interaction-boundary label to the closed catalog token grammar. */
export function pluginLogToken(value: string, fallback: string): string {
    const token = value
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9_.:-]+/g, "_")
        .replace(/^[^a-z0-9]+/, "")
        .slice(0, PLUGIN_LOG_TOKEN_MAX_LENGTH)
    return token.length > 0 ? token : fallback
}

/**
 * Decorate the named owned port methods at a composition seam. Each call emits
 * one trace-level port record before delegating with the original receiver,
 * arguments, result, and thrown error; the target object is never mutated.
 */
export function tracedPort<T extends object>(
    target: T,
    methods: Readonly<Record<string, TracedPortMethod>>,
    options: TracedPortOptions,
): T {
    const wrapped = Object.create(target) as Record<string, unknown>
    for (const [name, method] of Object.entries(methods)) {
        const original = (target as Record<string, unknown>)[name]
        if (typeof original !== "function") continue
        wrapped[name] = (...args: unknown[]) => {
            const label = typeof method === "function" ? method(args) : method
            options.trace({
                event: "plugin.port.call",
                level: "trace",
                attrs: {
                    port: pluginLogToken(options.port, "port"),
                    method: pluginLogToken(label, "unknown"),
                },
            })
            return Reflect.apply(original, target, args) as unknown
        }
    }
    return wrapped as T
}

export interface PluginLogTransportResultSuccess {
    readonly stored: true
    readonly dropped?: number
    readonly accepted?: number
    readonly filtered?: number
}

export interface PluginLogTransportResultFailure {
    readonly stored: false
    readonly reason?: PluginLogDropReason
}

export type PluginLogTransportResult = PluginLogTransportResultSuccess | PluginLogTransportResultFailure

export interface PluginLogClock {
    now(): number
}

export interface PluginLogTimer {
    setTimeout(callback: () => void, delayMs: number): unknown
    clearTimeout(handle: unknown): void
}

export interface PluginLogTransport {
    ingest(
        records: readonly PluginLogRecord[],
        origin: PluginLogOrigin,
        root: string,
    ): PluginLogTransportResult | Promise<PluginLogTransportResult>
}

export interface PluginLogOptions {
    readonly clock: PluginLogClock
    readonly timer: PluginLogTimer
    readonly transport: PluginLogTransport
}

export interface PluginLogStats {
    readonly queued: number
    readonly queuedBytes: number
    readonly inFlight: boolean
    readonly accepted: number
    readonly dropped: number
    readonly droppedByReason: Readonly<Record<PluginLogDropReason, number>>
}

interface QueueEntry {
    readonly origin: PluginLogOrigin
    readonly root: string
    readonly record: PluginLogRecord
    readonly bytes: number
    readonly telemetry: boolean
}

interface PendingDrop {
    readonly origin: PluginLogOrigin
    readonly root: string
    readonly reason: PluginLogDropReason
    count: number
}

interface Batch {
    readonly origin: PluginLogOrigin
    readonly root: string
    readonly entries: readonly QueueEntry[]
    readonly userCount: number
}

const RECORD_KEYS = new Set([
    "event",
    "level",
    "outcome",
    "dur_us",
    "corr",
    "span",
    "parent",
    "task",
    "session",
    "attrs",
])
const TOKEN_PATTERN = /^[a-z0-9][a-z0-9_.:-]*$/
const CORR_PATTERN = /^(?!0{32})[0-9a-f]{32}$/
const HEX_16_PATTERN = /^(?!0{16})[0-9a-f]{16}$/
const TASK_PATTERN = /^[A-Za-z0-9._-]{1,32}$/
const SESSION_PATTERN = /^[A-Za-z0-9._:-]{1,64}$/

function isPlainObject(value: unknown): value is Record<string, unknown> {
    return typeof value === "object" && value !== null && !Array.isArray(value)
}

function isAllowedText(value: unknown, allowed: readonly string[] | undefined): value is string {
    return typeof value === "string" && allowed?.includes(value) === true
}

function isValidFieldValue(field: LogFieldSchema, value: unknown): value is string | number | boolean {
    switch (field.kind) {
        case "number":
            return (
                typeof value === "number" &&
                Number.isInteger(value) &&
                (field.minimum === undefined || value >= field.minimum) &&
                (field.maximum === undefined || value <= field.maximum)
            )
        case "boolean":
            return typeof value === "boolean"
        case "text":
            return isAllowedText(value, field.allowedValues)
        case "token":
            return (
                typeof value === "string" &&
                value.length <= (field.maxLength ?? PLUGIN_LOG_TOKEN_MAX_LENGTH) &&
                TOKEN_PATTERN.test(value)
            )
        default:
            return false
    }
}

function validateAttrs(rawAttrs: unknown, schema: LogEventSchema): Record<string, string | number | boolean> | null {
    if (!isPlainObject(rawAttrs)) return null
    const fields = new Map(schema.fields.filter((field) => field.name !== "origin").map((field) => [field.name, field]))
    const attrs: Record<string, string | number | boolean> = {}
    for (const key of Object.keys(rawAttrs)) {
        const field = fields.get(key)
        if (field === undefined) return null
        const value = rawAttrs[key]
        if (!isValidFieldValue(field, value)) return null
        attrs[key] = value
    }
    return attrs
}

function assignLevel(input: Record<string, unknown>, record: PluginLogRecord): boolean {
    if (input.level === undefined) return true
    if (typeof input.level !== "string" || !(LOG_LEVELS as readonly string[]).includes(input.level)) return false
    record.level = input.level as LogLevel
    return true
}

function assignOutcome(input: Record<string, unknown>, schema: LogEventSchema, record: PluginLogRecord): boolean {
    if (input.outcome === undefined) return true
    if (typeof input.outcome !== "string" || !(LOG_OUTCOMES as readonly string[]).includes(input.outcome)) return false
    if (schema.outcomes.length > 0 && !schema.outcomes.includes(input.outcome)) return false
    record.outcome = input.outcome as LogOutcome
    return true
}

function assignDuration(input: Record<string, unknown>, record: PluginLogRecord): boolean {
    if (input.dur_us === undefined) return true
    if (typeof input.dur_us !== "number" || !Number.isInteger(input.dur_us) || input.dur_us < 0) return false
    record.dur_us = input.dur_us
    return true
}

function assignPatternedText(
    input: Record<string, unknown>,
    key: "corr" | "span" | "parent" | "task" | "session",
    pattern: RegExp,
    record: PluginLogRecord,
): boolean {
    const value = input[key]
    if (value === undefined) return true
    if (typeof value !== "string" || !pattern.test(value)) return false
    record[key] = value
    return true
}

function buildValidatedRecord(
    event: string,
    input: Record<string, unknown>,
    schema: LogEventSchema,
    attrs: Record<string, string | number | boolean>,
): PluginLogRecord | null {
    const record: PluginLogRecord = { event, attrs }
    if (!assignLevel(input, record)) return null
    if (!assignOutcome(input, schema, record)) return null
    if (!assignDuration(input, record)) return null
    if (!assignPatternedText(input, "corr", CORR_PATTERN, record)) return null
    if (!assignPatternedText(input, "span", HEX_16_PATTERN, record)) return null
    if (!assignPatternedText(input, "parent", HEX_16_PATTERN, record)) return null
    if (!assignPatternedText(input, "task", TASK_PATTERN, record)) return null
    if (!assignPatternedText(input, "session", SESSION_PATTERN, record)) return null
    return record
}

export function validatePluginLogRecord(
    input: unknown,
    events: Readonly<Record<string, LogEventSchema>> = LOG_EVENTS,
): ValidatedPluginLogRecord | null {
    if (!isPlainObject(input)) return null
    for (const key of Object.keys(input)) {
        if (!RECORD_KEYS.has(key)) return null
    }
    if (typeof input.event !== "string" || !Object.hasOwn(events, input.event)) return null
    const event = input.event
    const schema = events[event]
    const attrs = validateAttrs(input.attrs, schema)
    if (attrs === null) return null

    const record = buildValidatedRecord(event, input, schema, attrs)
    if (record === null) return null

    const bytes = JSON.stringify(record).length
    if (bytes > PLUGIN_LOG_RECORD_MAX_BYTES) return null
    return { record, bytes }
}

function isReservedRecord(record: PluginLogRecord): boolean {
    return (
        record.event === "logging.ingress.dropped" ||
        record.event === "ui.error" ||
        record.level === "error" ||
        record.level === "fatal"
    )
}

function zeroDropCounts(): Record<PluginLogDropReason, number> {
    const counts = {} as Record<PluginLogDropReason, number>
    for (const reason of LOG_INGRESS_DROP_REASONS) counts[reason] = 0
    return counts
}

export class PluginLog {
    private readonly clock: PluginLogClock
    private readonly timer: PluginLogTimer
    private readonly transport: PluginLogTransport
    private readonly normal: QueueEntry[] = []
    private readonly reserved: QueueEntry[] = []
    private normalBytes = 0
    private reservedBytes = 0
    private pendingDrops = new Map<string, PendingDrop>()
    private timerHandle: unknown = null
    private timerDueAt: number | null = null
    private inFlight: Promise<void> | null = null
    private flushing = false
    private accepted = 0
    private dropped = 0
    private readonly droppedByReason = zeroDropCounts()
    private backoffMs = 0
    private backoffUntil = 0

    constructor(options: PluginLogOptions) {
        this.clock = options.clock
        this.timer = options.timer
        this.transport = options.transport
    }

    enqueue(origin: PluginLogOrigin, record: unknown, root = ""): boolean {
        let validated: ValidatedPluginLogRecord | null
        try {
            validated = validatePluginLogRecord(record)
        } catch {
            this.recordDrop(root, origin, "rejected", 1)
            this.schedulePendingDrops()
            return false
        }
        if (validated === null) {
            this.recordDrop(root, origin, "rejected", 1)
            this.schedulePendingDrops()
            return false
        }

        const reserved = isReservedRecord(validated.record)
        const lane = reserved ? this.reserved : this.normal
        const laneRecords = lane.length
        const laneBytes = reserved ? this.reservedBytes : this.normalBytes
        const maxRecords = reserved ? PLUGIN_LOG_RESERVED_MAX_RECORDS : PLUGIN_LOG_NORMAL_MAX_RECORDS
        const maxBytes = reserved ? PLUGIN_LOG_RESERVED_MAX_BYTES : PLUGIN_LOG_NORMAL_MAX_BYTES
        if (laneRecords >= maxRecords || laneBytes + validated.bytes > maxBytes) {
            this.recordDrop(root, origin, "queue_full", 1)
            this.schedulePendingDrops()
            return false
        }

        lane.push({ origin, root, record: validated.record, bytes: validated.bytes, telemetry: false })
        if (reserved) this.reservedBytes += validated.bytes
        else this.normalBytes += validated.bytes
        this.accepted += 1
        this.schedule(this.queuedCount() >= PLUGIN_LOG_BATCH_MAX_RECORDS ? 0 : PLUGIN_LOG_FLUSH_MS)
        return true
    }

    stats(): PluginLogStats {
        return {
            queued: this.queuedCount(),
            queuedBytes: this.normalBytes + this.reservedBytes,
            inFlight: this.flushing,
            accepted: this.accepted,
            dropped: this.dropped,
            droppedByReason: { ...this.droppedByReason },
        }
    }

    async flush(): Promise<void> {
        if (this.timerHandle !== null) {
            this.timer.clearTimeout(this.timerHandle)
            this.timerHandle = null
            this.timerDueAt = null
        }
        if (this.flushing) {
            await this.inFlight
            return
        }
        if (this.queuedCount() === 0) return
        const now = this.clock.now()
        if (now < this.backoffUntil) {
            this.schedule(this.backoffUntil - now)
            return
        }

        this.flushing = true
        const task = this.runBatch()
        this.inFlight = task
        try {
            await task
        } finally {
            this.flushing = false
            this.inFlight = null
            this.materializeDrops()
            const queued = this.queuedCount()
            if (queued > 0) this.schedule(queued >= PLUGIN_LOG_BATCH_MAX_RECORDS ? 0 : PLUGIN_LOG_FLUSH_MS)
        }
    }

    private recordDrop(root: string, origin: PluginLogOrigin, reason: PluginLogDropReason, count: number): void {
        if (count <= 0) return
        this.dropped += count
        this.droppedByReason[reason] += count
        const key = `${root}\u0000${origin}\u0000${reason}`
        const pending = this.pendingDrops.get(key)
        if (pending === undefined) {
            this.pendingDrops.set(key, { root, origin, reason, count })
        } else {
            pending.count += count
        }
    }

    private schedulePendingDrops(): void {
        this.materializeDrops()
        this.schedule(this.queuedCount() >= PLUGIN_LOG_BATCH_MAX_RECORDS ? 0 : PLUGIN_LOG_FLUSH_MS)
    }

    private queuedCount(): number {
        return this.normal.length + this.reserved.length
    }

    private schedule(delayMs: number): void {
        if (this.flushing || this.queuedCount() === 0) return
        const now = this.clock.now()
        const dueAt = Math.max(now + delayMs, this.backoffUntil)
        if (this.timerHandle !== null && this.timerDueAt !== null && this.timerDueAt <= dueAt) return
        if (this.timerHandle !== null) this.timer.clearTimeout(this.timerHandle)
        this.timerDueAt = dueAt
        this.timerHandle = this.timer.setTimeout(
            () => {
                this.timerHandle = null
                this.timerDueAt = null
                void this.flush()
            },
            Math.max(0, dueAt - now),
        )
    }

    private async runBatch(): Promise<void> {
        const batch = this.dequeueBatch()
        let result: PluginLogTransportResult
        try {
            result = await this.transport.ingest(
                batch.entries.map((entry) => entry.record),
                batch.origin,
                batch.root,
            )
        } catch {
            this.recordDrop(batch.root, batch.origin, "transport_error", batch.userCount)
            return
        }
        if (result.stored) {
            this.backoffMs = 0
            this.backoffUntil = 0
            const dropped = result.dropped ?? 0
            if (dropped > 0) {
                this.recordDrop(batch.root, batch.origin, "rejected", Math.min(dropped, batch.userCount))
            }
            return
        }
        const reason = result.reason ?? "store_unavailable"
        this.recordDrop(batch.root, batch.origin, reason, batch.userCount)
        this.backoffMs =
            this.backoffMs === 0 ? PLUGIN_LOG_BACKOFF_MIN_MS : Math.min(this.backoffMs * 2, PLUGIN_LOG_BACKOFF_MAX_MS)
        this.backoffUntil = this.clock.now() + this.backoffMs
    }

    private dequeueBatch(): Batch {
        const reserved = this.reserved.length > 0
        const lane = reserved ? this.reserved : this.normal
        const origin = lane[0].origin
        const root = lane[0].root
        let count = 0
        while (
            count < lane.length &&
            count < PLUGIN_LOG_BATCH_MAX_RECORDS &&
            lane[count].origin === origin &&
            lane[count].root === root
        ) {
            count += 1
        }
        const entries = lane.splice(0, count)
        let bytes = 0
        let userCount = 0
        for (const entry of entries) {
            bytes += entry.bytes
            if (!entry.telemetry) userCount += 1
        }
        if (reserved) this.reservedBytes -= bytes
        else this.normalBytes -= bytes
        return { origin, root, entries, userCount }
    }

    private materializeDrops(): void {
        for (const [key, pending] of this.pendingDrops) {
            const record: PluginLogRecord = {
                event: "logging.ingress.dropped",
                attrs: { reason: pending.reason, count: pending.count },
            }
            const bytes = JSON.stringify(record).length
            if (
                this.reserved.length >= PLUGIN_LOG_RESERVED_MAX_RECORDS ||
                this.reservedBytes + bytes > PLUGIN_LOG_RESERVED_MAX_BYTES
            ) {
                break
            }
            this.reserved.push({
                origin: pending.origin,
                root: pending.root,
                record,
                bytes,
                telemetry: true,
            })
            this.reservedBytes += bytes
            this.pendingDrops.delete(key)
        }
    }
}
