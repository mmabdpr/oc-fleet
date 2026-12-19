import { createLoadingLog } from "./loading-log.ts"
import type { LoadingLog } from "./loading-log.ts"
import {
    type EngineClock,
    type EngineEnvironment,
    type EnginePorts,
    type EngineProcess,
    type EngineSpawn,
} from "./ports.ts"

type EngineResponse =
    { id: string | null; result: unknown } | { id: string | null; error: { message: string; code?: string } }

type Pending = {
    method: string
    resolve: (value: unknown) => void
    reject: (error: Error) => void
    timer: ReturnType<typeof setTimeout>
}

export type EngineCommand = {
    command: string
    args: string[]
    label: string
}

export type EngineStat = (path: string) => { mtimeMs: number } | null

export type EngineClientOptions = {
    dotnet?: string
    logging?: boolean
    ports: EnginePorts
    engineCommand?: () => EngineCommand | null
    statMtime?: EngineStat
    /** Overrides every method budget; intended for tests and unusual deployments. */
    requestTimeoutMs?: number
    readTimeoutMs?: number
    longTimeoutMs?: number
    idleStopMs?: number
}

export type EngineForOptions = {
    ports: EnginePorts
    engineCommand?: () => EngineCommand | null
    statMtime?: EngineStat
}

export type EngineResolveOptions = {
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
        existing &&
        existing.clientProtocol === ENGINE_PROTOCOL &&
        existing.clientVersion === ENGINE_VERSION &&
        existing.buildId === buildId
    ) {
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
    "refine",
    "remove_attachment",
    "restore",
    "retry",
    "review",
    "rule_add",
    "rule_archive",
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

/** A bounded engine request that expired; the child is stopped so a retry respawns it. */
export class EngineTimeoutError extends Error {
    readonly code = "engine_timeout"
    readonly method: string
    readonly timeoutMs: number

    constructor(method: string, timeoutMs: number, restarted: boolean) {
        const action = restarted
            ? "the engine was stopped and will restart on retry"
            : "a long request is still running, retry when it finishes"
        super(`oc-fleet engine timed out on ${method} after ${formatDeadline(timeoutMs)}; ${action}`)
        this.name = "EngineTimeoutError"
        this.method = method
        this.timeoutMs = timeoutMs
    }
}

export function isEngineTimeout(error: unknown): error is EngineTimeoutError {
    if (typeof error !== "object" || error === null) {
        return false
    }
    const value = error as { code?: unknown; message?: unknown }
    return (
        value.code === "engine_timeout" ||
        (typeof value.message === "string" && value.message.includes("oc-fleet engine timed out on"))
    )
}

function formatDeadline(timeoutMs: number): string {
    return timeoutMs >= 1_000 ? `${Math.round(timeoutMs / 1_000)}s` : `${timeoutMs}ms`
}

export type EnginePing = {
    ok: boolean
    root: string
    initialized: boolean
    version: string
    protocol: number
}

export type EngineEnsure = EnginePing & {
    restarted: boolean
}

export class EngineClient {
    readonly clientProtocol = ENGINE_PROTOCOL
    readonly clientVersion = ENGINE_VERSION
    readonly buildId: string
    private readonly root: string
    private readonly dotnet: string
    private readonly logging: boolean
    private readonly loading: LoadingLog
    private readonly clock: EngineClock
    private readonly environment: EngineEnvironment
    private readonly spawnProcess: EngineSpawn
    private readonly engineCommand: () => EngineCommand | null
    private readonly statMtime: EngineStat
    private readonly requestTimeoutMs: number | null
    private readonly readTimeoutMs: number
    private readonly longTimeoutMs: number
    private readonly idleStopMs: number
    private lastRoot: string
    private child: EngineProcess | null = null
    private spawnedBuildId: string | null = null
    private readonly pending = new Map<string, Pending>()
    private sequence = 0
    private stdout = ""
    private stderr = ""
    private lastError: string | null = null
    private idleTimer: ReturnType<typeof setTimeout> | null = null

    constructor(root: string, options: EngineClientOptions) {
        this.root = root
        this.lastRoot = root
        this.logging = options.logging ?? true
        this.loading = createLoadingLog(options.ports.filesystem)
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
    }

    async call<T = unknown>(
        method: string,
        params: Record<string, unknown> = {},
        root: string = this.root,
    ): Promise<T> {
        try {
            return await this.callOnce<T>(method, params, root)
        } catch (error) {
            if (!isUnknownMethod(error)) {
                throw error
            }
            // A plugin hot reload can keep an engine child from an older build alive.
            // Restart it and retry once so new methods are not permanently unavailable.
            this.log("engine_restart", { reason: "unknown_method", method, trigger_root: root })
            this.stop("unknown_method")
            return await this.callOnce<T>(method, params, root)
        }
    }

    private log(event: string, data: Record<string, unknown> = {}, root = this.lastRoot): void {
        if (!this.logging) return
        this.loading.append(root, event, {
            ...data,
            root,
            owner_root: this.root,
            pid: this.child?.pid,
        })
    }

    private async callOnce<T = unknown>(method: string, params: Record<string, unknown>, root: string): Promise<T> {
        this.lastRoot = root
        await this.ensureStarted(root)
        this.scheduleIdleStop()
        const child = this.child
        if (!child || !child.stdin.writable) {
            throw new Error(this.lastError ?? "oc-fleet engine is not running")
        }

        const id = `req-${++this.sequence}`
        const payload = `${JSON.stringify({ id, method, params: { ...params, root } })}\n`
        const timeoutMs = this.deadlineFor(method)
        return await new Promise<T>((resolve, reject) => {
            const timer = setTimeout(() => {
                const item = this.pending.get(id) as Pending
                // A long request already in flight explains the wait; keep it
                // alive instead of killing work that may be about to finish.
                const busyWithLong = this.hasPendingLong(item)
                this.log("engine_timeout", {
                    method,
                    timeout_ms: timeoutMs,
                    pending: this.pending.size,
                    restart: !busyWithLong,
                })
                this.pending.delete(id)
                if (!busyWithLong) {
                    // A stuck short request means the child is not making
                    // progress; stop it so the next request spawns a fresh one.
                    this.stop("timeout")
                }
                reject(new EngineTimeoutError(method, timeoutMs, !busyWithLong))
            }, timeoutMs)

            this.pending.set(id, {
                method,
                resolve: (value) => resolve(value as T),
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

    /** True while a long git, network, tool, or file-write request is in flight. */
    private hasPendingLong(exclude?: Pending): boolean {
        return [...this.pending.values()].some((entry) => entry !== exclude && isLongMethod(entry.method))
    }

    async ping(root: string = this.root): Promise<EnginePing> {
        return await this.call("ping", {}, root)
    }

    /**
     * Ensure the shared engine process matches both the plugin protocol and the
     * published engine version. A stale or missing child is replaced exactly once.
     */
    async ensure(root: string = this.root): Promise<EngineEnsure> {
        const started = this.clock.now()
        this.lastRoot = root
        this.log("ensure_start", { method: "ensure", trigger_root: root })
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
        if (initialMismatch !== null || staleBuild) {
            // Never replace the engine while it is doing long git, network, or
            // tool work: a transient ping timeout is not a reason to kill an
            // operation that may still be writing a merge or worktree.
            if (this.hasPendingLong()) {
                const error = new Error(
                    "oc-fleet engine is busy with a long request; retry when it finishes" +
                        (pingError ? `: ${errorMessage(pingError)}` : ""),
                    { cause: pingError },
                )
                this.log("ensure_end", {
                    method: "ensure",
                    ok: false,
                    duration_ms: this.clock.now() - started,
                    error: error.message,
                    busy: true,
                })
                throw error
            }
            this.log("engine_restart", {
                reason: initialMismatch ?? "stale_build",
                trigger_root: root,
            })
            this.stop(initialMismatch ?? "stale_build")
            restarted = true
            try {
                info = await this.ping(root)
            } catch (error) {
                this.log("ensure_end", {
                    method: "ensure",
                    ok: false,
                    duration_ms: this.clock.now() - started,
                    error: errorMessage(error),
                })
                throw new Error(`oc-fleet engine is not available after restart for ${root}: ${errorMessage(error)}`, {
                    cause: error,
                })
            }
        }

        // If no engine was pingable above, the restart branch either produced one or threw.
        const finalInfo = info as EnginePing
        const reason = mismatch(finalInfo)
        if (reason) {
            this.log("ensure_end", {
                method: "ensure",
                ok: false,
                duration_ms: this.clock.now() - started,
                error: reason,
            })
            throw new Error(`oc-fleet engine ${reason}; rebuild the engine or update the plugin so they match`)
        }

        this.log("engine_ready", {
            version: finalInfo.version,
            protocol: finalInfo.protocol,
        })
        this.log("ensure_end", {
            method: "ensure",
            ok: true,
            duration_ms: this.clock.now() - started,
            version: finalInfo.version,
            protocol: finalInfo.protocol,
            restarted,
        })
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

    stop(reason = "requested"): void {
        if (this.idleTimer) {
            clearTimeout(this.idleTimer)
            this.idleTimer = null
        }
        const child = this.child
        if (child) {
            this.log("engine_stop", { reason, pid: child.pid }, this.lastRoot)
        }
        this.child = null
        this.spawnedBuildId = null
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

    private async ensureStarted(root: string): Promise<void> {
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
        this.log("engine_spawn_start", { command: command.label, trigger_root: root }, root)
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
        this.stdout = ""
        this.stderr = ""
        this.lastError = null
        this.log("engine_spawn", { trigger_root: root, pid: child.pid }, root)

        child.stdout.setEncoding("utf8")
        child.stderr.setEncoding("utf8")
        child.stdout.on("data", (chunk: string) => this.onStdout(chunk))
        child.stderr.on("data", (chunk: string) => {
            this.stderr = (this.stderr + chunk).slice(-4_000)
            console.error(`[oc-fleet engine] ${chunk.trimEnd()}`)
        })
        child.on("error", (error) => {
            this.lastError = `${command.label}: ${error.message}`
            this.log("engine_error", { error: error.message }, root)
            this.failAll(new Error(this.lastError))
        })
        child.on("exit", (code, signal) => {
            // A superseded child can exit after its replacement spawned (stop()
            // sends SIGTERM and the exit event arrives asynchronously). Only the
            // current child may clear tracking or reject the replacement's calls.
            if (this.child !== child) {
                return
            }
            const pid = child.pid
            this.child = null
            this.spawnedBuildId = null
            if (this.idleTimer) {
                clearTimeout(this.idleTimer)
                this.idleTimer = null
            }
            const detail = this.stderr.trim()
            const message = `oc-fleet engine exited (${code ?? signal ?? "unknown"})${detail ? `: ${detail}` : ""}`
            this.lastError = message
            this.log(
                "engine_exit",
                {
                    trigger_root: root,
                    pid,
                    code,
                    signal,
                    error: detail ? detail.slice(-300) : undefined,
                },
                root,
            )
            this.failAll(new Error(message))
        })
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
                console.error(`[oc-fleet engine] ignored non-JSON output: ${line}`)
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
                const error = new Error(response.error.message) as Error & { code?: string }
                error.code = response.error.code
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
    return info ? `${target}@${info.mtimeMs}` : target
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

function mismatch(info: EnginePing): string | null {
    if (!info.ok) {
        return "reported not ok"
    }
    if (info.protocol !== ENGINE_PROTOCOL) {
        return `protocol mismatch (expected ${ENGINE_PROTOCOL}, got ${info.protocol ?? "legacy"})`
    }
    if (info.version !== ENGINE_VERSION) {
        return `version mismatch (expected ${ENGINE_VERSION}, got ${info.version ?? "unknown"})`
    }
    return null
}

function errorMessage(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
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
