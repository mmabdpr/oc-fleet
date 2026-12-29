import { scrubSessionIds } from "./loop-session.ts"
import type { PluginLogDropReason, PluginLogOrigin, PluginLogRecord } from "./plugin-log.ts"
import {
    type EngineClock,
    type EngineEnvironment,
    type EnginePorts,
    type EngineProcess,
    type EngineSpawn,
} from "./ports.ts"

type EngineResponse =
    | { id: string | null | undefined; result: unknown }
    | { id: string | null | undefined; error: { message: string; code?: string } }

interface Pending {
    method: string
    startedAt: number
    resolve: (value: unknown) => void
    reject: (error: Error) => void
    timer: ReturnType<typeof setTimeout>
}

interface StderrBuffer {
    line: string
    discarding: boolean
    tail: string
}

export interface EngineCommand {
    command: string
    args: string[]
    label: string
}

export type EngineStat = (path: string) => { mtimeMs: number } | null

export interface EngineLogSink {
    enqueue(origin: PluginLogOrigin, record: unknown, root: string): boolean
}

export interface EngineClientOptions {
    dotnet?: string
    logging?: boolean
    pluginLog?: EngineLogSink
    ports: EnginePorts
    engineCommand?: () => EngineCommand | null
    statMtime?: EngineStat
    /** Overrides every method budget; intended for tests and unusual deployments. */
    requestTimeoutMs?: number
    readTimeoutMs?: number
    longTimeoutMs?: number
    idleStopMs?: number
    /** Pause between read retries; defaults to a real timer. */
    sleep?: (ms: number) => Promise<void>
    /** Upper bound on the wall time one read may spend across all of its retries. */
    readRetryBudgetMs?: number
    /** Pauses between read retries; the number of entries is the retry count. */
    readRetryDelaysMs?: readonly number[]
}

export interface EngineForOptions {
    ports: EnginePorts
    engineCommand?: () => EngineCommand | null
    statMtime?: EngineStat
    pluginLog?: EngineLogSink
}

export interface EngineResolveOptions {
    environment: EngineEnvironment
}

type EngineRegistry = typeof globalThis & {
    __ocFleetEngine?: EngineClient
    /** Registry from the previous per-root transport; stopped on first use. */
    __ocFleetEngines?: Map<string, EngineClient>
}

const registry = globalThis as EngineRegistry

/** One engine per OpenCode server/process, shared across plugin hot reloads and project roots. */
export function engineFor(root: string, options: EngineForOptions): EngineClient {
    const legacy = registry.__ocFleetEngines
    if (legacy) {
        for (const engine of legacy.values()) {
            engine.stop()
        }
        delete registry.__ocFleetEngines
    }

    const ports = options.ports
    const engineCommand = options.engineCommand ?? (() => resolveEngine({ environment: ports.environment }))
    const statMtime = options.statMtime ?? ports.environment.statMtime
    const buildId = engineBuildId(engineCommand(), statMtime)

    const existing = registry.__ocFleetEngine
    if (
        existing?.clientProtocol === ENGINE_PROTOCOL &&
        existing.clientVersion === ENGINE_VERSION &&
        existing.buildId === buildId
    ) {
        if (options.pluginLog && existing instanceof EngineClient) existing.attachLogSink(options.pluginLog)
        return existing
    }
    if (existing) {
        // A plugin hot reload can leave a child from an older build registered.
        // Replace it so the next call spawns the current build instead of reusing it.
        existing.stop("replaced")
    }
    const engine = new EngineClient(root, { ...options, ports })
    registry.__ocFleetEngine = engine
    return engine
}

const IDLE_STOP_MS = 10 * 60_000
const STDERR_LIMIT = 4_000
export const ENGINE_INGEST_TIMEOUT_MS = 1_000
export const ENGINE_PROTOCOL = 12
export const ENGINE_VERSION = "0.8.1"
/** Deadline for ordinary engine reads; normal board calls answer in milliseconds. */
export const ENGINE_READ_TIMEOUT_MS = 10_000
/** Ceiling for methods that do real git, network, or process work. */
export const ENGINE_LONG_TIMEOUT_MS = 10 * 60_000

// Methods that can legitimately run for a long time. Everything else is a
// short read whose deadline keeps a stalled engine from hanging the GUI for
// ten minutes. Both budgets remain bounded; neither relies on the host request
// timeout.
const LONG_METHODS = new Set([
    "claim",
    "claim_next",
    "deliver",
    "delivery",
    "delivery_review",
    "export",
    "finish",
    "gc",
    "import",
    "integrate",
    "merge_pr",
    "open_attachment",
    "quota",
    "sync_now",
    "sync_plan",
    "tool",
])

// File-backed mutations can take longer than a read on a slow disk and must
// not be interrupted by the short read deadline. They share the long ceiling
// with git, network, and process work so the engine never kills an in-flight
// write halfway through updating board or attachment state.
const FILE_WRITE_METHODS = new Set([
    "add",
    "archive",
    "assume",
    "attach",
    "attach_file",
    "block",
    "board_review",
    "board_review_complete",
    "cancel",
    "checkpoint",
    "dep",
    "handoff",
    "green",
    "heartbeat",
    "init",
    "loop_decision",
    "loop_pause",
    "loop_reset",
    "loop_resume",
    "loop_tick",
    "loop_ticker",
    "postmortem_add",
    "postmortem_close",
    "postmortem_update",
    "recover",
    "red",
    "refine",
    "remove_attachment",
    "restore",
    "retry",
    "review",
    "rule_add",
    "rule_archive",
    "tdd_skip",
    "tdd_map",
    "tdd_revert",
    "term_add",
    "term_archive",
    "term_update",
    "rule_update",
    "rules_review",
    "rules_review_complete",
    "submit",
    "sync_disable",
    "sync_enable",
    "unblock",
    "verify",
])

function isLongMethod(method: string): boolean {
    return LONG_METHODS.has(method) || FILE_WRITE_METHODS.has(method)
}

/**
 * Read-only methods that are safe to retry and to serve concurrently. This set
 * mirrors the engine's query catalog minus anything long or file-writing; a
 * method is never in both this set and the long/write sets.
 */
const READ_METHODS = new Set([
    "attachments",
    "board",
    "board_review_status",
    "context",
    "delivery_list",
    "delivery_status",
    "list",
    "glossary",
    "glossary_show",
    "loop_status",
    "needs_tick",
    "postmortem_show",
    "postmortems",
    "rule_show",
    "rules",
    "rules_review_status",
    "show",
    "spawn_target",
    "stats",
    "status",
    "sync_status",
    "board_tasks",
])

/** Pauses between automatic read retries: at most three retries per read. */
export const ENGINE_READ_RETRY_DELAYS_MS: readonly number[] = [250, 1_000, 3_000]
/** Wall-time ceiling for one read including every retry, so a wedged engine fails fast. */
export const ENGINE_READ_RETRY_BUDGET_MS = 30_000

/** True for a short read-only method that may be retried and served concurrently. */
export function isReadMethod(method: string): boolean {
    return READ_METHODS.has(method) && !isLongMethod(method)
}

/** The long request an engine was busy with when a short request gave up. */
export interface EngineBusyHolder {
    method: string
    ageMs: number
}

/** A bounded engine request that expired; the child is stopped so a retry respawns it. */
export class EngineTimeoutError extends Error {
    readonly code = "engine_timeout"
    readonly method: string
    readonly timeoutMs: number
    readonly busy: EngineBusyHolder | null

    constructor(method: string, timeoutMs: number, restarted: boolean, busy: EngineBusyHolder | null = null) {
        const action = restarted
            ? "the engine was stopped and will restart on retry"
            : busy
              ? `engine busy with ${busy.method} (${formatAge(busy.ageMs)}), retry when it finishes`
              : "a long request is still running, retry when it finishes"
        super(`oc-fleet engine timed out on ${method} after ${formatDeadline(timeoutMs)}; ${action}`)
        this.name = "EngineTimeoutError"
        this.method = method
        this.timeoutMs = timeoutMs
        this.busy = busy
    }
}

function formatAge(ageMs: number): string {
    return ageMs >= 60_000 ? `${String(Math.round(ageMs / 60_000))}m` : `${String(Math.round(ageMs / 1_000))}s`
}

export type EngineErrorClass = "timeout" | "busy" | "transport" | "engine"

export interface EngineFailure {
    errorClass: EngineErrorClass
    busyMethod?: string
    busyAgeMs?: number
}

const BUSY_MESSAGE = /engine busy running ([A-Za-z0-9_]+)/

/**
 * Classify an engine failure for logging and user messages. The engine's busy
 * rejection only carries text, so the holder is parsed defensively and its age
 * is reported only when the client itself observed it.
 */
export function classifyEngineError(error: unknown): EngineFailure {
    if (error instanceof EngineTimeoutError) {
        return {
            errorClass: "timeout",
            ...(error.busy ? { busyMethod: error.busy.method, busyAgeMs: error.busy.ageMs } : {}),
        }
    }
    const value = typeof error === "object" && error !== null ? (error as { code?: unknown; message?: unknown }) : {}
    const text = typeof value.message === "string" ? value.message : ""
    const holder = BUSY_MESSAGE.exec(text)?.[1]
    if (value.code === "busy" || holder !== undefined) {
        return { errorClass: "busy", ...(holder === undefined ? {} : { busyMethod: holder }) }
    }
    return { errorClass: isEngineError(error) ? "engine" : "transport" }
}

/** One-line reason naming the real cause of an engine failure, with the holder when known. */
export function describeEngineFailure(error: unknown): string {
    const failure = classifyEngineError(error)
    const text = errorMessage(error)
    if (failure.errorClass === "busy" || failure.errorClass === "timeout") {
        const holder = failure.busyMethod ? ` with ${failure.busyMethod}` : ""
        return `${failure.errorClass === "busy" ? "engine busy" : "engine timeout"}${holder}: ${text}`
    }
    return `${failure.errorClass === "engine" ? "engine error" : "engine transport"}: ${text}`
}

function formatDeadline(timeoutMs: number): string {
    return timeoutMs >= 1_000 ? `${String(Math.round(timeoutMs / 1_000))}s` : `${String(timeoutMs)}ms`
}

export interface EnginePing {
    ok: boolean
    root: string
    initialized: boolean
    version: string
    protocol: number
    capabilities?: string[]
}

export type EngineEnsure = EnginePing & {
    restarted: boolean
}

export type EngineIngestResult =
    | { stored: true; accepted: number; filtered: number; dropped: number }
    | { stored: false; reason: PluginLogDropReason }

export class EngineClient {
    readonly clientProtocol: number = ENGINE_PROTOCOL
    readonly clientVersion: string = ENGINE_VERSION
    readonly buildId: string
    private readonly root: string
    private readonly dotnet: string
    private readonly logging: boolean
    private pluginLog: EngineLogSink | undefined
    private readonly clock: EngineClock
    private readonly environment: EngineEnvironment
    private readonly spawnProcess: EngineSpawn
    private readonly engineCommand: () => EngineCommand | null
    private readonly statMtime: EngineStat
    private readonly requestTimeoutMs: number | null
    private readonly readTimeoutMs: number
    private readonly longTimeoutMs: number
    private readonly idleStopMs: number
    private readonly sleep: (ms: number) => Promise<void>
    private readonly readRetryBudgetMs: number
    private readonly readRetryDelaysMs: readonly number[]
    private readonly inFlightReads = new Map<string, Promise<unknown>>()
    private lastRoot: string
    private child: EngineProcess | null = null
    private spawnedBuildId: string | null = null
    private readonly pending = new Map<string, Pending>()
    private sequence = 0
    private stdout = ""
    private lastError: string | null = null
    private idleTimer: ReturnType<typeof setTimeout> | null = null
    private capabilities: ReadonlySet<string> | null = null
    private ingestInFlight = false

    constructor(root: string, options: EngineClientOptions) {
        this.root = root
        this.lastRoot = root
        this.logging = options.logging ?? true
        this.pluginLog = options.pluginLog
        this.clock = options.ports.clock
        this.environment = options.ports.environment
        this.spawnProcess = options.ports.spawn
        this.dotnet = options.dotnet ?? this.environment.variable("OC_FLEET_DOTNET") ?? "dotnet"
        this.engineCommand = options.engineCommand ?? (() => resolveEngine({ environment: this.environment }))
        this.statMtime = options.statMtime ?? this.environment.statMtime
        this.buildId = engineBuildId(this.engineCommand(), this.statMtime)
        this.requestTimeoutMs = options.requestTimeoutMs ?? null
        this.readTimeoutMs = options.readTimeoutMs ?? ENGINE_READ_TIMEOUT_MS
        this.longTimeoutMs = options.longTimeoutMs ?? ENGINE_LONG_TIMEOUT_MS
        this.idleStopMs = options.idleStopMs ?? IDLE_STOP_MS
        this.sleep = options.sleep ?? ((ms) => new Promise((resolve) => setTimeout(resolve, ms)))
        this.readRetryBudgetMs = options.readRetryBudgetMs ?? ENGINE_READ_RETRY_BUDGET_MS
        this.readRetryDelaysMs = options.readRetryDelaysMs ?? ENGINE_READ_RETRY_DELAYS_MS
    }

    async call<T = unknown>(
        method: string,
        params: Record<string, unknown> = {},
        root: string = this.root,
    ): Promise<T> {
        if (!isReadMethod(method)) {
            // Writes and long work are never retried: a second attempt could repeat a side effect.
            return await this.attempt<T>(method, params, root, 1)
        }
        // Identical reads in flight share one request so a refresh storm cannot pile up behind a busy engine.
        const key = `${root}\u0000${method}\u0000${JSON.stringify(params)}`
        const shared = this.inFlightReads.get(key)
        if (shared) return (await shared) as T
        const flight = this.callReadWithRetry<T>(method, params, root).finally(() => {
            this.inFlightReads.delete(key)
        })
        this.inFlightReads.set(key, flight)
        return await flight
    }

    private async callReadWithRetry<T>(method: string, params: Record<string, unknown>, root: string): Promise<T> {
        const started = this.clock.now()
        let attempt = 0
        for (;;) {
            attempt += 1
            try {
                return await this.attempt<T>(method, params, root, attempt)
            } catch (error) {
                const delay = this.readRetryDelaysMs.at(attempt - 1)
                const failure = classifyEngineError(error)
                const transient = failure.errorClass === "timeout" || failure.errorClass === "busy"
                if (!transient || delay === undefined || this.clock.now() - started + delay > this.readRetryBudgetMs) {
                    throw error
                }
                await this.sleep(delay)
            }
        }
    }

    /** One request/response with the hot-reload restart, logging every failure as plugin.engine.rpc_failed. */
    private async attempt<T>(
        method: string,
        params: Record<string, unknown>,
        root: string,
        attempt: number,
    ): Promise<T> {
        const started = this.clock.now()
        try {
            return await this.callWithRestart<T>(method, params, root)
        } catch (error) {
            this.logRpcFailed(method, error, attempt, this.clock.now() - started, root)
            throw error
        }
    }

    private async callWithRestart<T>(method: string, params: Record<string, unknown>, root: string): Promise<T> {
        try {
            return await this.callOnce<T>(method, params, root)
        } catch (error) {
            if (!isUnknownMethod(error)) {
                throw error
            }
            // A plugin hot reload can keep an engine child from an older build alive.
            // Restart it and retry once so new methods are not permanently unavailable.
            this.logLifecycle("restart", root)
            this.stop("unknown_method")
            return await this.callOnce<T>(method, params, root)
        }
    }

    private logRpcFailed(method: string, error: unknown, attempt: number, durationMs: number, root: string): void {
        if (!this.logging || !this.pluginLog) return
        const failure = classifyEngineError(error)
        this.pluginLog.enqueue(
            "plugin",
            {
                event: "plugin.engine.rpc_failed",
                attrs: {
                    method: logToken(method),
                    duration_ms: Math.max(0, Math.round(durationMs)),
                    error_class: failure.errorClass,
                    attempt: Math.min(attempt, 10),
                    ...(failure.busyMethod ? { busy_method: logToken(failure.busyMethod) } : {}),
                    ...(failure.busyAgeMs === undefined
                        ? {}
                        : { busy_age_ms: Math.max(0, Math.round(failure.busyAgeMs)) }),
                },
            },
            root,
        )
    }

    attachLogSink(sink: EngineLogSink): void {
        this.pluginLog = sink
    }

    private logLifecycle(action: "spawn" | "ready" | "exit" | "restart" | "stop", root = this.lastRoot): void {
        if (!this.logging || !this.pluginLog) return
        this.pluginLog.enqueue("plugin", { event: "plugin.engine.lifecycle", attrs: { action } }, root)
    }

    private async callOnce<T = unknown>(method: string, params: Record<string, unknown>, root: string): Promise<T> {
        this.lastRoot = root
        this.ensureStarted(root)
        this.scheduleIdleStop()
        const child = this.child
        if (!child?.stdin.writable) {
            throw new Error(this.lastError ?? "oc-fleet engine is not running")
        }

        const id = `req-${String(++this.sequence)}`
        const concurrent = isReadMethod(method) && this.capabilities?.has("concurrent_requests") === true
        const payload = `${JSON.stringify({ id, method, params: { ...params, root }, ...(concurrent ? { concurrent: true } : {}) })}\n`
        const timeoutMs = this.deadlineFor(method)
        return await new Promise<T>((resolve, reject) => {
            const timer = setTimeout(() => {
                const item = this.pending.get(id)
                // A long request already in flight explains the wait; keep it
                // alive instead of killing work that may be about to finish.
                const holder = this.pendingLongHolder(item)
                const busyWithLong = holder !== null
                this.pending.delete(id)
                if (!busyWithLong) {
                    // A stuck short request means the child is not making
                    // progress; stop it so the next request spawns a fresh one.
                    this.stop("timeout")
                }
                reject(new EngineTimeoutError(method, timeoutMs, !busyWithLong, holder))
            }, timeoutMs)

            this.pending.set(id, {
                method,
                startedAt: this.clock.now(),
                resolve: (value) => {
                    resolve(value as T)
                },
                reject,
                timer,
            })

            child.stdin.write(payload, (error) => {
                if (error) {
                    const item = this.pending.get(id)
                    if (item) {
                        clearTimeout(item.timer)
                        this.pending.delete(id)
                        reject(error)
                    }
                }
            })
        })
    }

    private deadlineFor(method: string): number {
        if (this.requestTimeoutMs !== null) {
            return this.requestTimeoutMs
        }
        return isLongMethod(method) ? this.longTimeoutMs : this.readTimeoutMs
    }

    /** The oldest long request in flight, with its age, or null when none is running. */
    private pendingLongHolder(exclude?: Pending): EngineBusyHolder | null {
        let oldest: Pending | null = null
        for (const entry of this.pending.values()) {
            if (entry === exclude || !isLongMethod(entry.method)) continue
            if (oldest === null || entry.startedAt < oldest.startedAt) oldest = entry
        }
        return oldest ? { method: oldest.method, ageMs: Math.max(0, this.clock.now() - oldest.startedAt) } : null
    }

    /** True while a long git, network, tool, or file-write request is in flight. */
    private hasPendingLong(exclude?: Pending): boolean {
        return [...this.pending.values()].some((entry) => entry !== exclude && isLongMethod(entry.method))
    }

    async ping(root: string = this.root): Promise<EnginePing> {
        const info = await this.call<EnginePing>("ping", {}, root)
        this.rememberCapabilities(info)
        return info
    }

    /**
     * Send one bounded log batch to the attached engine without spawning, touching
     * the idle timer, or going through the unknown-method restart path.
     */
    async ingest(
        records: readonly PluginLogRecord[],
        origin: PluginLogOrigin,
        root: string = this.root,
    ): Promise<EngineIngestResult> {
        const child = this.child
        if (!child || child.killed) return { stored: false, reason: "no_engine" }
        if (!this.capabilities?.has("log_ingest")) return { stored: false, reason: "no_capability" }
        if (this.ingestInFlight) return { stored: false, reason: "engine_busy" }
        if (!child.stdin.writable) return { stored: false, reason: "transport_error" }

        this.ingestInFlight = true
        try {
            const id = `req-${String(++this.sequence)}`
            const payload = `${JSON.stringify({
                id,
                method: "log_ingest",
                params: { root, origin, records },
            })}\n`
            const result = await new Promise<unknown>((resolve, reject) => {
                const timer = setTimeout(() => {
                    this.pending.delete(id)
                    reject(new Error("oc-fleet engine timed out on log_ingest"))
                }, ENGINE_INGEST_TIMEOUT_MS)

                const item = { method: "log_ingest", startedAt: this.clock.now(), resolve, reject, timer }
                this.pending.set(id, item)
                try {
                    child.stdin.write(payload, (error) => {
                        if (!error) return
                        const pending = this.pending.get(id)
                        if (!pending) return
                        clearTimeout(pending.timer)
                        this.pending.delete(id)
                        reject(error)
                    })
                } catch (error) {
                    clearTimeout(timer)
                    this.pending.delete(id)
                    throw error
                }
            })
            return this.finishIngest(parseIngestResult(result))
        } catch (error) {
            if (isUnknownMethod(error)) {
                this.capabilities = new Set()
                return this.finishIngest({ stored: false, reason: "rejected" })
            }
            if (isEngineError(error)) return this.finishIngest({ stored: false, reason: "rejected" })
            return this.finishIngest({ stored: false, reason: "transport_error" })
        }
    }

    private finishIngest(result: EngineIngestResult): EngineIngestResult {
        this.ingestInFlight = false
        return result
    }

    private rememberCapabilities(info: EnginePing): void {
        this.capabilities = new Set(Array.isArray(info.capabilities) ? info.capabilities : [])
    }

    /**
     * Ensure the shared engine process matches both the plugin protocol and the
     * published engine version. A stale or missing child is replaced exactly once.
     */
    async ensure(root: string = this.root): Promise<EngineEnsure> {
        this.lastRoot = root
        let info: EnginePing | undefined
        let pingError: unknown
        try {
            info = await this.ping(root)
        } catch (error) {
            // No engine is running yet, or a short ping may have expired.
            pingError = error
        }

        const initialMismatch = info ? mismatch(info) : "missing"
        // A running child can report a matching protocol/version while the engine
        // target on disk was rebuilt after that child started; replace that build too.
        const staleBuild = initialMismatch === null && this.buildIsStale()
        let restarted = false
        let finalInfo: EnginePing
        if (info && initialMismatch === null && !staleBuild) {
            finalInfo = info
        } else {
            // Never replace the engine while it is doing long git, network, or
            // tool work: a transient ping timeout is not a reason to kill an
            // operation that may still be writing a merge or worktree.
            if (this.hasPendingLong()) {
                const error = new Error(
                    "oc-fleet engine is busy with a long request; retry when it finishes" +
                        (pingError ? `: ${errorMessage(pingError)}` : ""),
                    { cause: pingError },
                )
                throw error
            }
            this.logLifecycle("restart", root)
            this.stop(initialMismatch ?? "stale_build")
            restarted = true
            try {
                finalInfo = await this.ping(root)
            } catch (error) {
                throw new Error(`oc-fleet engine is not available after restart for ${root}: ${errorMessage(error)}`, {
                    cause: error,
                })
            }
        }

        const reason = mismatch(finalInfo)
        if (reason) {
            throw new Error(`oc-fleet engine ${reason}; rebuild the engine or update the plugin so they match`)
        }

        this.logLifecycle("ready", root)
        return {
            ok: true,
            root: finalInfo.root || root,
            initialized: finalInfo.initialized,
            version: finalInfo.version,
            protocol: finalInfo.protocol,
            restarted,
        }
    }

    async ensureCompatible(root: string = this.root): Promise<void> {
        await this.ensure(root)
    }

    stop(_reason = "requested"): void {
        if (this.idleTimer) {
            clearTimeout(this.idleTimer)
            this.idleTimer = null
        }
        const child = this.child
        if (child) {
            this.logLifecycle("stop", this.lastRoot)
        }
        this.child = null
        this.spawnedBuildId = null
        this.capabilities = null
        if (child && !child.killed) {
            child.kill("SIGTERM")
        }

        for (const item of this.pending.values()) {
            clearTimeout(item.timer)
            item.reject(new Error("oc-fleet engine stopped"))
        }
        this.pending.clear()
    }

    private scheduleIdleStop(): void {
        if (this.idleTimer) {
            clearTimeout(this.idleTimer)
        }
        this.idleTimer = setTimeout(() => {
            this.idleTimer = null
            if (this.pending.size > 0) {
                this.scheduleIdleStop()
                return
            }
            this.stop("idle")
        }, this.idleStopMs)
        this.idleTimer.unref()
    }

    private buildIsStale(): boolean {
        const spawnedBuildId = this.spawnedBuildId
        if (spawnedBuildId === null) {
            // No child of ours is tracked. A tracked child always carries the id
            // of the build it was spawned from, so this only covers an engine
            // this client never spawned: never kill an engine we do not own.
            return false
        }
        // Only the child this client spawned can be replaced; a build id change
        // means the engine target on disk was rebuilt after the child started.
        return engineBuildId(this.engineCommand(), this.statMtime) !== spawnedBuildId
    }

    private ensureStarted(root: string): void {
        if (this.child && !this.child.killed) {
            return
        }

        const command = this.engineCommand()
        if (!command) {
            throw new Error(
                "cannot find the oc-fleet engine; build it with `dotnet build -c Release` or set OC_FLEET_ENGINE",
            )
        }

        // Capture the build the child is about to run before spawning: a rebuild
        // that lands meanwhile must leave this older id recorded so the next
        // ensure() still replaces the child.
        const buildId = engineBuildId(command, this.statMtime)
        const child = this.spawnProcess(command.command, command.args, {
            // The root travels with every request; the process cwd is only a neutral fallback.
            cwd: this.environment.home(),
            env: this.environment.variables({
                DOTNET_NOLOGO: "1",
                DOTNET_CLI_TELEMETRY_OPTOUT: "1",
                DOTNET_EnableDiagnostics: "0",
            }),
            stdio: ["pipe", "pipe", "pipe"],
        })
        this.child = child
        this.spawnedBuildId = buildId
        this.capabilities = null
        this.stdout = ""
        this.lastError = null
        this.logLifecycle("spawn", root)

        const stderr: StderrBuffer = { line: "", discarding: false, tail: "" }
        child.stdout.setEncoding("utf8")
        child.stderr.setEncoding("utf8")
        child.stdout.on("data", (chunk: string) => {
            this.onStdout(chunk)
        })
        child.stderr.on("data", (chunk: string) => {
            this.onStderr(stderr, chunk)
        })
        child.on("error", (error) => {
            this.lastError = `${command.label}: ${error.message}`
            this.failAll(new Error(this.lastError))
        })
        child.on("exit", (code, signal) => {
            // A superseded child can exit after its replacement spawned (stop()
            // sends SIGTERM and the exit event arrives asynchronously). Only the
            // current child may clear tracking or reject the replacement's calls.
            if (this.child !== child) {
                return
            }
            this.child = null
            this.spawnedBuildId = null
            this.capabilities = null
            if (this.idleTimer) {
                clearTimeout(this.idleTimer)
                this.idleTimer = null
            }
            this.flushStderrLine(stderr)
            const detail = stderr.tail.trim()
            const message = `oc-fleet engine exited (${String(code ?? signal ?? "unknown")})${detail ? `: ${detail}` : ""}`
            this.lastError = message
            this.logLifecycle("exit", root)
            this.failAll(new Error(message))
        })
    }

    private forwardStderrLine(stderr: StderrBuffer, line: string): void {
        console.error(`[oc-fleet engine] ${scrubSessionIds(line.trimEnd())}`)
        stderr.tail += `${line}\n`
        while (stderr.tail.length > STDERR_LIMIT) {
            stderr.tail = stderr.tail.slice(stderr.tail.indexOf("\n") + 1)
        }
    }

    private onStderr(stderr: StderrBuffer, chunk: string): void {
        let text = chunk
        if (stderr.discarding) {
            const newline = text.indexOf("\n")
            if (newline < 0) {
                return
            }
            stderr.discarding = false
            text = text.slice(newline + 1)
        }
        stderr.line += text
        let newline = stderr.line.indexOf("\n")
        while (newline >= 0) {
            const line = stderr.line.slice(0, newline)
            stderr.line = stderr.line.slice(newline + 1)
            this.forwardStderrLine(stderr, line)
            newline = stderr.line.indexOf("\n")
        }
        if (stderr.line.length > STDERR_LIMIT) {
            stderr.line = ""
            stderr.discarding = true
        }
    }

    private flushStderrLine(stderr: StderrBuffer): void {
        if (stderr.line.length === 0) {
            return
        }
        const line = stderr.line
        stderr.line = ""
        this.forwardStderrLine(stderr, line)
    }

    private onStdout(chunk: string): void {
        this.stdout += chunk
        for (;;) {
            const newline = this.stdout.indexOf("\n")
            if (newline < 0) {
                return
            }

            const line = this.stdout.slice(0, newline).trim()
            this.stdout = this.stdout.slice(newline + 1)
            if (line.length === 0) {
                continue
            }

            let response: EngineResponse
            try {
                response = JSON.parse(line) as EngineResponse
            } catch {
                console.error(`[oc-fleet engine] ignored non-JSON output: ${scrubSessionIds(line)}`)
                continue
            }

            if (response.id === null || response.id === undefined) {
                continue
            }

            const item = this.pending.get(response.id)
            if (!item) {
                continue
            }

            clearTimeout(item.timer)
            this.pending.delete(response.id)
            if ("error" in response) {
                const error = new Error(response.error.message) as Error & { code?: string; engineError?: boolean }
                error.code = response.error.code
                error.engineError = true
                item.reject(error)
            } else {
                item.resolve(response.result)
            }
        }
    }

    private failAll(error: Error): void {
        for (const item of this.pending.values()) {
            clearTimeout(item.timer)
            item.reject(error)
        }
        this.pending.clear()
    }
}

/**
 * Identity of the engine build a client would spawn: the resolved target plus its
 * modification time. A rebuild in place changes the id even when the reported
 * product version and protocol stay the same.
 */
export function engineBuildId(command: EngineCommand | null, statMtime: EngineStat): string {
    const target = command ? (command.args[0] ?? command.command) : null
    if (!target) {
        return "no-engine"
    }
    const info = statMtime(target)
    return info ? `${target}@${String(info.mtimeMs)}` : target
}

export function resolveEngine(options: EngineResolveOptions): EngineCommand | null {
    const environment = options.environment
    const here = environment.moduleDirectory(import.meta.url)
    const repoRoot = environment.join(here, "..", "..")
    const candidates = [
        environment.variable("OC_FLEET_ENGINE"),
        environment.join(repoRoot, "src", "OcFleet.Engine", "bin", "Release", "net11.0", "oc-fleet-engine.dll"),
        environment.join(repoRoot, "artifacts", "engine", "oc-fleet-engine.dll"),
        environment.join(environment.home(), ".local", "share", "oc-fleet", "engine", "oc-fleet-engine.dll"),
    ].filter((candidate): candidate is string => Boolean(candidate))

    for (const candidate of candidates) {
        if (!environment.exists(candidate)) {
            continue
        }

        if (candidate.endsWith(".dll")) {
            return {
                command: environment.variable("OC_FLEET_DOTNET") ?? "dotnet",
                args: [candidate],
                label: candidate,
            }
        }

        return { command: candidate, args: [], label: candidate }
    }

    return null
}

function mismatch(info: { ok: boolean; protocol?: number | null; version?: string | null }): string | null {
    if (!info.ok) {
        return "reported not ok"
    }
    if (info.protocol !== ENGINE_PROTOCOL) {
        return `protocol mismatch (expected ${String(ENGINE_PROTOCOL)}, got ${String(info.protocol ?? "legacy")})`
    }
    if (info.version !== ENGINE_VERSION) {
        return `version mismatch (expected ${ENGINE_VERSION}, got ${info.version ?? "unknown"})`
    }
    return null
}

function logToken(value: string): string {
    const token = value
        .toLowerCase()
        .replace(/[^a-z0-9_.:-]/g, "_")
        .slice(0, 64)
    return /^[a-z0-9]/.test(token) ? token : `m${token}`.slice(0, 64)
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
}

function parseIngestResult(result: unknown): EngineIngestResult {
    if (typeof result !== "object" || result === null) return { stored: false, reason: "transport_error" }
    const ack = result as { stored?: unknown; accepted?: unknown; filtered?: unknown; dropped?: unknown }
    if (ack.stored === false) return { stored: false, reason: "store_unavailable" }
    if (ack.stored !== true) return { stored: false, reason: "transport_error" }
    return {
        stored: true,
        accepted: typeof ack.accepted === "number" ? ack.accepted : 0,
        filtered: typeof ack.filtered === "number" ? ack.filtered : 0,
        dropped: typeof ack.dropped === "number" ? ack.dropped : 0,
    }
}

function isEngineError(error: unknown): boolean {
    return error instanceof Error && "engineError" in error
}

export function isUnknownMethod(error: unknown): boolean {
    if (typeof error !== "object" || error === null) {
        return false
    }
    const value = error as { code?: unknown; message?: unknown }
    return (
        value.code === "unknown_method" ||
        (typeof value.message === "string" && value.message.includes("unknown method"))
    )
}
