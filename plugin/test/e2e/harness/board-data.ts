import type { EnsureResult, PauseResult, TickResult } from "../../../src/tui-controller.ts"
import type {
    BoardStatus,
    BoardTask,
    LoopInfo,
    LoopState,
    QuotaPlan,
    Stats,
    SyncStatus,
} from "../../../src/tui-types.ts"

export type BoardDataPort = {
    call(method: string, params?: Record<string, unknown>): unknown
    ensure(): EnsureResult
    loop(): LoopInfo
    tick(): TickResult
    pause(): PauseResult
    resume(): Record<string, never>
}

export type BoardFetch = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>

function makeTask(overrides: Partial<BoardTask> & Pick<BoardTask, "id" | "title" | "status">): BoardTask {
    return {
        touches: ["plugin/src/tui.tsx"],
        size: "S",
        risk: "standard",
        priority: 10,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

const tasks: BoardTask[] = [
    makeTask({
        id: "T-0101",
        title: "Backlog alpha",
        status: "backlog",
        priority: 10,
        updated_at: "2026-01-01T00:00:00Z",
    }),
    makeTask({
        id: "T-0102",
        title: "Backlog beta",
        status: "backlog",
        priority: 30,
        updated_at: "2026-01-03T00:00:00Z",
    }),
    makeTask({
        id: "T-0103",
        title: "Backlog gamma",
        status: "backlog",
        priority: 20,
        updated_at: "2026-01-02T00:00:00Z",
    }),
    makeTask({
        id: "T-0201",
        title: "Ready alpha",
        status: "ready",
        priority: 10,
        updated_at: "2026-01-01T00:00:00Z",
    }),
    makeTask({
        id: "T-0202",
        title: "Ready beta",
        status: "ready",
        priority: 30,
        updated_at: "2026-01-03T00:00:00Z",
    }),
    makeTask({
        id: "T-0203",
        title: "Ready gamma",
        status: "ready",
        priority: 20,
        updated_at: "2026-01-02T00:00:00Z",
    }),
]

const status: BoardStatus = {
    root: "/repo",
    counts: { backlog: 3, ready: 3, doing: 0, review: 0, blocked: 0, done: 0, cancelled: 0, archived: 0 },
    wip: { doing: 0, max: 3, review: 0, load: 0, max_load: 4, mode: "auto" },
    needs_tick: false,
    reasons: [],
    in_flight: [],
    reviews_pending: [],
    delivery_pending: [],
    ready: [],
    blocked: [],
    done_unintegrated: [],
    expired_leases: [],
    generated_at: "2026-01-04T00:00:00Z",
    plugin_version: "0.8.23",
    engine_version: "1.0.0",
    engine_protocol: 4,
}

const loopInfo: LoopInfo = { paused: false, ticks: 0 }
const loopState: LoopState = {
    ticks: 0,
    consecutive_failures: 0,
    context_limit: 100000,
    no_progress_backoff_seconds: 30,
    paused: false,
}
const stats: Stats = {
    total: tasks.length,
    counts: { backlog: 3, ready: 3 },
    throughput_7d: 0,
    review_block_rate: 0,
    blocked_reasons: {},
    active_assumptions: 0,
    by_risk: {},
}
const quota: QuotaPlan = {
    generated_at: "2026-01-04T00:00:00Z",
    smart: [],
    healthy: [],
    degraded: false,
    probe_ok: true,
    cached: false,
}
const sync: SyncStatus = {
    config_exists: false,
    config: {
        schema: 1,
        enabled: false,
        provider: "github",
        mode: "pull",
        board: {},
        mapping: {},
        import_new: false,
        export_new: false,
        close_remote_on_done: false,
        conflict_policy: "skip",
    },
    state: { schema: 1, conflicts: 0 },
    link_count: 0,
    by_status: {},
}

function rpcResult(method: string, params?: Record<string, unknown>): unknown {
    switch (method) {
        case "list":
        case "board_tasks":
            return tasks
        case "status":
            return status
        case "show":
            return tasks.find((task) => task.id === params?.id) ?? tasks[0]
        case "loop_status":
            return loopState
        case "stats":
            return stats
        case "quota":
            return quota
        case "sync_status":
            return sync
        default:
            return undefined
    }
}

/** Owned deterministic board data port used by the real terminal host fixture. */
export function createBoardDataPort(): BoardDataPort {
    return {
        call(method, params) {
            return rpcResult(method, params)
        },
        ensure() {
            return { initialized: true }
        },
        loop() {
            return loopInfo
        },
        tick() {
            return { started: false }
        },
        pause() {
            return { paused: false }
        },
        resume() {
            return {}
        },
    }
}

function requestUrl(input: RequestInfo | URL): string {
    if (typeof input === "string") return input
    if (input instanceof URL) return input.href
    return input.url
}

export type BoardRpcInput = {
    method?: string
    params?: Record<string, unknown>
}

/** Maps one plugin RPC method and input to its deterministic response output. */
export function boardRpcOutput(port: BoardDataPort, method: string, input: BoardRpcInput): unknown {
    switch (method) {
        case "call":
            return { result: port.call(String(input.method), input.params) }
        case "ensure":
            return port.ensure()
        case "loop":
            return port.loop()
        case "tick":
            return port.tick()
        case "pause":
            return port.pause()
        case "resume":
            return port.resume()
        default:
            return undefined
    }
}

/**
 * Owned fetch adapter that serves the real OpenCode client's RPC requests
 * from the deterministic board data port without network access.
 */
export function createBoardFetch(port: BoardDataPort): BoardFetch {
    return async (input, init) => {
        const pathname = new URL(requestUrl(input)).pathname
        const prefix = "/api/rpc/oc-fleet/"
        if (!pathname.startsWith(prefix)) return new Response(null, { status: 404 })
        const method = decodeURIComponent(pathname.slice(prefix.length))
        const rawBody = typeof init?.body === "string" ? init.body : "{}"
        const body = JSON.parse(rawBody) as {
            input?: BoardRpcInput
        }
        const payload = body.input ?? {}
        const output = boardRpcOutput(port, method, payload)
        if (output === undefined) return new Response(null, { status: 404 })
        return new Response(JSON.stringify({ output }), {
            status: 200,
            headers: { "content-type": "application/json" },
        })
    }
}
