import { mkdtemp, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import type { JSX } from "solid-js"
import { createComponent } from "solid-js"
import { createMutable } from "solid-js/store"
import { render } from "solid-js/web"
import { afterEach, describe, expect, it, vi } from "vitest"
import { PluginContextProvider } from "@opencode/plugin/tui"
import plugin, * as tuiModule from "../src/tui.tsx"
import type { BoardStatus, BoardTask, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "../src/tui-types.ts"
import {
    PAGE_SIZE,
    createFleetActions,
    laneTasksFor,
    type DialogPort,
    type FleetActionPorts,
} from "../src/tui-controller.ts"
import { CARD_CONTENT_WIDTH, displayWidth, popupSize } from "../src/tui-view.ts"
import {
    defaultSortState,
    type AttachmentMetadata,
    type ColumnSort,
    type SortKey,
    type SortState,
} from "../src/ui-model.ts"

const directEngine = vi.hoisted(() => {
    const calls: Array<{ method: string; params?: Record<string, unknown>; root: string }> = []
    const roots: string[] = []
    const client = {
        call: async (method: string, params: Record<string, unknown> | undefined, root: string) => {
            calls.push({ method, params, root })
            return {}
        },
    }
    return { calls, roots, client }
})

vi.mock("../src/engine", () => ({
    engineFor: (root: string) => {
        directEngine.roots.push(root)
        return directEngine.client
    },
}))

type ViewMode = "panel" | "popup"
type PanelInput = { name: string; focused: boolean; width: number; close: () => void }
type SlotClaim = { append?: string; render: (panel: PanelInput) => JSX.Element }
type KeyCommand = { id: string; run: (input?: unknown) => unknown; enabled?: () => boolean }
type KeyLayer = { mode: string; priority: number; enabled?: () => boolean; commands: KeyCommand[] }
type ToastCall = { message: string; variant?: string }
type DialogCall = { kind: string; options: Record<string, unknown> }

type FakeTheme = {
    background?: { base?: string }
    text: {
        base: string
        muted: string
        feedback?: {
            info?: { base?: string }
            error?: { base?: string }
            warning?: { base?: string }
            success?: { base?: string }
        }
    }
}

type FakeRoute = { type: "home" } | { type: "session"; sessionID: string }

type FakeHost = {
    location?: { directory: string }
    data: { location: { default: () => { directory: string } } }
    client: {
        rpc: () => unknown
        session: {
            inbox: {
                list: (input: {
                    sessionID: string
                }) => Promise<
                    Array<{ id: string; type: "user"; payload: { text: string } } | { id: string; type: "synthetic" }>
                >
                cancel: (input: { sessionID: string; id: string }) => Promise<unknown>
            }
        }
    }
    storage: {
        store: <Value extends object>(
            key: string,
            options: { initial: Value },
        ) => readonly [Value, (mutation: (draft: Value) => void) => Promise<void>]
    }
    theme: FakeTheme
    renderer: { width: number; height: number }
    keymap: { layer: (factory: () => KeyLayer) => void }
    ui: {
        toast: { show: (options: { message: string; variant?: string }) => void }
        dialog: {
            alert: (options: { title: string; message: string }) => Promise<void>
            confirm: (options: { title: string; message: string }) => Promise<boolean | undefined>
            prompt: (options: { title: string; value?: string }) => Promise<string | undefined>
            select: (options: { title: string }) => Promise<unknown>
        }
        panel: { open: (name: string, options: unknown) => boolean; close: () => void }
        router: { current: () => FakeRoute; navigate: (destination: FakeRoute) => void }
        tabs: { focus: (sessionID: string) => boolean }
        slot: (claim: SlotClaim) => void
    }
}

type PluginSetupContext = Parameters<typeof plugin.setup>[0]

type Engine = {
    calls: Array<{ method: string; params?: Record<string, unknown> }>
    tuiLogs: Array<{
        input: { root: string; records: Array<{ event: string; attrs: Record<string, unknown> }> }
        options?: Record<string, unknown>
    }>
    on: (method: string, handler: (params?: Record<string, unknown>) => unknown) => void
    call: (input: { root: string; method: string; params?: Record<string, unknown> }) => Promise<{ result: unknown }>
    ensure: () => Promise<unknown>
    loop: () => Promise<LoopInfo>
    tick: (input: { force: boolean; parent?: string }) => Promise<unknown>
    pause: () => Promise<unknown>
    resume: () => Promise<unknown>
    restart_loop: (input: { expected_session?: string; parent?: string }) => Promise<unknown>
    tui_log: (
        input: { root: string; records: Array<{ event: string; attrs: Record<string, unknown> }> },
        options?: { location?: { directory: string } },
    ) => Promise<{ accepted: number }>
}

function createEngine(): Engine {
    const handlers = new Map<string, (params?: Record<string, unknown>) => unknown>()
    const calls: Engine["calls"] = []
    const tuiLogs: Engine["tuiLogs"] = []
    const run = async (method: string, params?: Record<string, unknown>) => {
        calls.push({ method, params })
        const handler = handlers.get(method)
        return handler ? await handler(params) : undefined
    }
    return {
        calls,
        on: (method, handler) => handlers.set(method, handler),
        call: async (input) => ({ result: await run(input.method, input.params) }),
        ensure: () => run("ensure"),
        loop: async () => (await run("loop")) as LoopInfo,
        tick: (input) => run("tick", input),
        pause: () => run("pause"),
        resume: () => run("resume"),
        restart_loop: (input) => run("restart_loop", input),
        tuiLogs,
        tui_log: async (input, options) => {
            tuiLogs.push({ input, options })
            return { accepted: input.records.length }
        },
    }
}

function createDialogs() {
    const calls: DialogCall[] = []
    const queue = {
        alerts: [] as Array<void>,
        confirms: [] as Array<boolean | undefined>,
        prompts: [] as Array<string | undefined>,
        selects: [] as unknown[],
    }
    let held: Promise<void> | undefined
    let release: (() => void) | undefined
    const wait = async () => {
        const promise = held
        if (!promise) return
        held = undefined
        await promise
        release = undefined
    }
    const port = {
        alert: async (options: { title: string; message: string }) => {
            calls.push({ kind: "alert", options })
            await wait()
            queue.alerts.shift()
        },
        confirm: async (options: { title: string; message: string }) => {
            calls.push({ kind: "confirm", options })
            await wait()
            return queue.confirms.shift()
        },
        prompt: async (options: { title: string; value?: string }) => {
            calls.push({ kind: "prompt", options })
            await wait()
            return queue.prompts.shift()
        },
        select: async (options: { title: string }) => {
            calls.push({ kind: "select", options })
            await wait()
            return queue.selects.shift()
        },
    }
    return {
        port,
        calls,
        queue,
        gate: () => {
            held = new Promise<void>((resolve) => {
                release = resolve
            })
        },
        release: () => release?.(),
    }
}

type HarnessOptions = {
    viewMode?: ViewMode
    withLocation?: boolean
    withFeedback?: "full" | "empty" | "missing"
    withBackground?: boolean
    route?: FakeRoute
    focusResult?: boolean
    panelOpen?: boolean
    width?: number
    height?: number
    sort?: SortState
}

function createHarness(options: HarnessOptions = {}) {
    const engine = createEngine()
    const dialogs = createDialogs()
    const layers: KeyLayer[] = []
    const slots: SlotClaim[] = []
    const toasts: ToastCall[] = []
    const focusCalls: string[] = []
    const navigations: FakeRoute[] = []
    const opens: Array<{ name: string; options: unknown }> = []
    let closes = 0
    let route: FakeRoute = options.route ?? { type: "session", sessionID: "s-current" }
    const view = createMutable({ mode: options.viewMode ?? "panel" })
    const sort = createMutable<Record<string, unknown>>({ ...options.sort })
    let panelOpen = options.panelOpen ?? true
    let focusResult = options.focusResult ?? true
    let inboxCancel: () => Promise<unknown> = async () => ({})
    const feedback =
        options.withFeedback === "missing"
            ? undefined
            : options.withFeedback === "empty"
              ? { info: {}, error: {}, warning: {}, success: {} }
              : {
                    info: { base: "#00ffff" },
                    error: { base: "#ff0000" },
                    warning: { base: "#ffff00" },
                    success: { base: "#00ff00" },
                }
    const theme: FakeTheme = {
        ...(options.withBackground === false ? {} : { background: { base: "#101010" } }),
        text: { base: "#ffffff", muted: "#888888", ...(feedback ? { feedback } : {}) },
    }
    const host: FakeHost = {
        ...(options.withLocation === false ? {} : { location: { directory: "/sessions/repo" } }),
        data: { location: { default: () => ({ directory: "/workspace/repo" }) } },
        client: {
            rpc: () => engine,
            session: {
                inbox: {
                    list: async () => [
                        { id: "inbox-1", type: "user", payload: { text: "fleet tick" } },
                        { id: "inbox-2", type: "user", payload: { text: "a user question" } },
                        { id: "inbox-3", type: "synthetic" },
                    ],
                    cancel: () => inboxCancel(),
                },
            },
        },
        storage: {
            store: <Value extends object>(key: string, _storeOptions: { initial: Value }) => {
                const store = (key === "oc-fleet-tui-sort" ? sort : view) as Value
                return [
                    store,
                    async (mutation: (draft: Value) => void) => {
                        mutation(store)
                    },
                ] as const
            },
        },
        theme,
        renderer: { width: options.width ?? 100, height: options.height ?? 30 },
        keymap: {
            layer: (factory) => {
                layers.push(factory())
            },
        },
        ui: {
            toast: {
                show: (toast) => {
                    toasts.push({ message: toast.message, variant: toast.variant })
                },
            },
            dialog: dialogs.port,
            panel: {
                open: (name, panelOptions) => {
                    opens.push({ name, options: panelOptions })
                    return panelOpen
                },
                close: () => {
                    closes += 1
                },
            },
            router: {
                current: () => route,
                navigate: (destination) => {
                    navigations.push(destination)
                    route = destination
                },
            },
            tabs: {
                focus: (sessionID) => {
                    focusCalls.push(sessionID)
                    return focusResult
                },
            },
            slot: (claim) => {
                slots.push(claim)
            },
        },
    }
    const context = host as unknown as PluginSetupContext
    return {
        host,
        context,
        engine,
        dialogs,
        layers,
        slots,
        toasts,
        focusCalls,
        navigations,
        opens,
        closeCount: () => closes,
        setRoute: (next: FakeRoute) => {
            route = next
        },
        setPanelOpen: (next: boolean) => {
            panelOpen = next
        },
        setFocusResult: (next: boolean) => {
            focusResult = next
        },
        setInboxCancel: (next: () => Promise<unknown>) => {
            inboxCancel = next
        },
        view,
        sort,
    }
}

type Harness = ReturnType<typeof createHarness>

type Mounted = {
    harness: Harness
    panel: PanelInput
    container: HTMLElement
    dispose: () => void
}

async function settle(rounds = 80) {
    for (let index = 0; index < rounds; index += 1) await Promise.resolve()
}

async function mount(
    harness: Harness,
    panel: Partial<PanelInput> = {},
    options: { settle?: boolean } = {},
): Promise<Mounted> {
    await plugin.setup(harness.context)
    const claim = harness.slots[0]
    if (!claim) throw new Error("the plugin did not register a session.panel slot")
    const input: PanelInput = {
        name: "oc-fleet.board",
        focused: true,
        width: harness.host.renderer.width,
        close: vi.fn(),
        ...panel,
    }
    const container = document.createElement("div")
    document.body.append(container)
    const dispose = render(
        () =>
            createComponent(PluginContextProvider, {
                value: harness.context,
                get children() {
                    return claim.render(input)
                },
            }),
        container,
    )
    if (options.settle !== false) await settle()
    return { harness, panel: input, container, dispose }
}

function text(container: ParentNode): string {
    return container.textContent ?? ""
}

function findByText(container: ParentNode, label: string): Element {
    const match = [...container.querySelectorAll("text")].find((element) => element.textContent?.includes(label))
    if (!match) throw new Error(`missing rendered text: ${label}\n${text(container)}`)
    return match
}

function findExactNth(container: ParentNode, label: string, index: number): Element {
    const matches = [...container.querySelectorAll("text")].filter((node) => node.textContent === label)
    const element = matches[index]
    if (!element) throw new Error(`missing exact text: ${label} (#${index})\n${text(container)}`)
    return element
}

function laneHeader(container: ParentNode, title: string): string {
    return findExactNth(container, title, 0).parentElement?.textContent ?? ""
}

function laneText(container: ParentNode, title: string): string {
    return findExactNth(container, title, 0).parentElement?.parentElement?.textContent ?? ""
}

function mousePress(element: Element) {
    element.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }))
}

function mouseRelease(element: Element) {
    element.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, cancelable: true }))
}

// A full mouse click is the default test interaction: host dialogs open on
// release, so a press alone must not activate them.
function click(container: ParentNode, label: string) {
    const element = findByText(container, label)
    mousePress(element)
    mouseRelease(element)
    return element
}

function press(container: ParentNode, label: string) {
    return click(container, label)
}

function pressOnly(container: ParentNode, label: string) {
    const element = findByText(container, label)
    mousePress(element)
    return element
}

function pressExact(container: ParentNode, label: string) {
    mousePress(findExactNth(container, label, 0))
}

function pressNthExact(container: ParentNode, label: string, index: number) {
    mousePress(findExactNth(container, label, index))
}

function clickNthExact(container: ParentNode, label: string, index: number) {
    const element = findExactNth(container, label, index)
    mousePress(element)
    mouseRelease(element)
}

function command(harness: Harness, id: string): KeyCommand {
    const match = harness.layers.flatMap((layer) => layer.commands).find((item) => item.id === id)
    if (!match) throw new Error(`missing keymap command: ${id}`)
    return match
}

function layer(harness: Harness, priority: number): KeyLayer {
    const match = harness.layers.find((item) => item.priority === priority)
    if (!match) throw new Error(`missing keymap layer: ${priority}`)
    return match
}

const silentDialog: DialogPort = {
    alert: async () => {},
    confirm: async () => undefined,
    prompt: async () => undefined,
    select: async () => undefined,
}

function createActionPorts(overrides: Partial<FleetActionPorts> = {}): FleetActionPorts {
    return {
        root: () => "/repo",
        viewMode: () => "panel",
        setViewMode: () => {},
        routeIsSession: () => false,
        openPanel: () => true,
        closePanel: () => {},
        dialog: silentDialog,
        toast: () => {},
        logError: () => {},
        currentSession: () => undefined,
        focusSession: () => true,
        navigateSession: () => {},
        call: async () => ({}),
        initDirect: async () => ({}),
        ensure: async () => ({}),
        loop: async () => ({ paused: false }),
        tick: async () => ({ started: false }),
        pause: async () => ({ paused: false }),
        resume: async () => ({}),
        restartLoop: async () => ({}),
        inboxList: async () => [],
        inboxCancel: async () => ({}),
        ...overrides,
    }
}

function makeTask(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Ship the board",
        status: "ready",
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
        updated_at: "2026-01-02T00:00:00Z",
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

function makeStatus(overrides: Partial<BoardStatus> = {}): BoardStatus {
    return {
        root: "/repo",
        counts: { backlog: 1, ready: 1, doing: 1, review: 1, blocked: 1, done: 1, cancelled: 0, archived: 1 },
        wip: { doing: 1, max: 3, review: 1, load: 2, max_load: 4, mode: "auto" },
        needs_tick: true,
        reasons: ["ready work"],
        in_flight: [],
        reviews_pending: [],
        delivery_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        generated_at: "2026-01-02T00:00:00Z",
        plugin_version: "0.8.22",
        engine_version: "1.2.3",
        engine_protocol: 4,
        ...overrides,
    }
}

const sparseTask = makeTask({ id: "T-0002", title: "Sparse task", status: "doing", touches: [] })

const fullTask = makeTask({
    id: "T-0100",
    title: "Populated detail",
    status: "review",
    owner: "worker",
    parent_id: "T-0001",
    body: "# Body\nImplementation notes",
    acceptance: "## Acceptance\n- must pass\n```\ncode()\n```\nplain text",
    checkpoint: "checkpoint notes",
    blocked_reason: "waiting for input",
    deps: ["T-0002"],
    children: [{ id: "T-0101", title: "Child task", status: "ready" }],
    reviews: [
        {
            id: 1,
            at: "2026-01-03T00:00:00Z",
            model_family: "reviewer",
            verdict: "APPROVE",
            summary: "looks good",
            findings: "",
        },
    ],
    verifications: [{ id: 1, at: "2026-01-03T01:00:00Z", status: "PASS", evidence: "tests passed" }],
    events: Array.from({ length: 14 }, (_, index) => ({
        id: index,
        at: "2026-01-03T02:00:00Z",
        kind: "checkpoint",
        actor: index % 2 === 0 ? "worker" : undefined,
    })),
    delivery: {
        url: "https://example.test/pr/7",
        pull_request_number: 7,
        base_branch: "fleet/T-0001",
        stack_parent_id: "T-0001",
        stack_order: 2,
        checks_total: 2,
        checks_passing: 1,
        checks_pending: 1,
        checks_failing: 0,
        review_state: "approved",
        mergeable: "clean",
    },
    sync_reference: "#7",
    head_sha: "abcdef1234567890",
    review_count: 2,
    approvals: 1,
    verify_required: true,
    verified: true,
})

const boardTasks = [
    makeTask({
        id: "T-0300",
        title: "Ready work",
        status: "ready",
        owner: "worker",
        deps: ["T-0001"],
        review_count: 2,
        approvals: 1,
        verify_required: true,
        delivery: { pull_request_number: 9 },
    }),
    sparseTask,
    fullTask,
    makeTask({ id: "T-0400", title: "Blocked work", status: "blocked", blocked_reason: "dependency" }),
    makeTask({ id: "T-0500", title: "Done work", status: "done", integrated_at: "2026-01-03T00:00:00Z" }),
    makeTask({
        id: "T-0600",
        title: "Archived work",
        status: "done",
        archived_at: "2026-01-03T00:00:00Z",
    }),
]

const fullStats: Stats = {
    total: 6,
    counts: { ready: 1, doing: 1, review: 1 },
    throughput_7d: 4,
    cycle_time_median_minutes: 90,
    review_block_rate: 0.25,
    blocked_reasons: { dependency: 2, "waiting for input": 1 },
    active_assumptions: 2,
    by_risk: {},
}

const fullLoop: LoopInfo = { paused: false, session: "s-loop", parent: "s-parent", running: true, ticks: 3 }
const fullLoopState: LoopState = {
    ticks: 5,
    next_tick_at: "2026-01-04T00:00:00Z",
    phase: "running",
    consecutive_failures: 1,
    context_limit: 100000,
    no_progress_backoff_seconds: 30,
    paused: false,
}
const fullQuota: QuotaPlan = {
    generated_at: "2026-01-04T00:00:00Z",
    smart: [{ family: "primary", model: "primary", status: "ok" }],
    healthy: [{ family: "primary", model: "primary", status: "ok" }],
    degraded: false,
    probe_ok: true,
    cached: false,
    selected: [{ family: "primary", model: "primary", status: "ok" }],
}
const fullSync: SyncStatus = {
    config_exists: true,
    config: {
        schema: 1,
        enabled: true,
        provider: "github",
        mode: "pull",
        board: { owner: "acme", repo: "fleet", number: 1 },
        mapping: { ready: "Todo" },
        import_new: true,
        export_new: false,
        close_remote_on_done: true,
        conflict_policy: "skip",
    },
    state: { schema: 1, conflicts: 1, last_result: "ok" },
    link_count: 2,
    by_status: {},
}

function wireFullBoard(harness: Harness, overrides: { tasks?: BoardTask[]; status?: BoardStatus } = {}) {
    const tasks = overrides.tasks ?? boardTasks
    harness.engine.on("list", () => tasks)
    harness.engine.on("status", () => overrides.status ?? makeStatus())
    harness.engine.on("loop", () => fullLoop)
    harness.engine.on("loop_status", () => fullLoopState)
    harness.engine.on("stats", () => fullStats)
    harness.engine.on("quota", () => fullQuota)
    harness.engine.on("sync_status", () => fullSync)
    harness.engine.on("show", (params) => tasks.find((task) => task.id === params?.id) ?? fullTask)
    harness.engine.on("delivery", () => ({ pull_request_number: 7, checks_state: "green" }))
}

function wirePaginatedBoard(harness: Harness, readTasks: () => BoardTask[]) {
    const sorted = () =>
        [...readTasks()].sort(
            (left, right) =>
                left.priority - right.priority ||
                left.created_at.localeCompare(right.created_at) ||
                left.id.localeCompare(right.id),
        )
    const counts = () => {
        const result: Record<string, number> = {
            backlog: 0,
            ready: 0,
            doing: 0,
            review: 0,
            blocked: 0,
            done: 0,
            cancelled: 0,
            archived: 0,
        }
        for (const item of readTasks()) {
            const lane = item.archived_at ? "archived" : item.status
            result[lane] = (result[lane] ?? 0) + 1
        }
        return result
    }
    harness.engine.on("list", (params) => {
        const offset = Number(params?.offset ?? 0)
        const limit = Number(params?.limit ?? PAGE_SIZE)
        const rows = params?.include_archived === true ? sorted() : sorted().filter((item) => !item.archived_at)
        return rows.slice(offset, offset + limit)
    })
    harness.engine.on("status", () => makeStatus({ counts: counts() }))
    harness.engine.on("loop", () => fullLoop)
    harness.engine.on("loop_status", () => fullLoopState)
    harness.engine.on("stats", () => fullStats)
    harness.engine.on("quota", () => fullQuota)
    harness.engine.on("sync_status", () => fullSync)
    harness.engine.on("show", (params) => readTasks().find((item) => item.id === params?.id) ?? fullTask)
    harness.engine.on("delivery", () => ({ pull_request_number: 7, checks_state: "green" }))
}

function pagedBoardTasks(): BoardTask[] {
    const statuses = ["backlog", "ready", "review", "blocked", "done", "cancelled"] as const
    const epoch = (seconds: number) => new Date(Date.UTC(2026, 0, 1, 0, 0, seconds)).toISOString()
    const fillers = Array.from({ length: PAGE_SIZE }, (_, index) =>
        makeTask({
            id: `T-${6000 + index}`,
            title: `Task ${index}`,
            status: statuses[index % statuses.length],
            priority: 1 + (index % 70),
            created_at: epoch(index),
            updated_at: epoch(1000 + index),
            touches: [`src/file-${index}.ts`],
        }),
    )
    return [
        ...fillers,
        makeTask({
            id: "T-7001",
            title: "Doing one",
            status: "doing",
            priority: 85,
            size: "M",
            created_at: epoch(3000),
            updated_at: epoch(3001),
            started_at: epoch(3000),
        }),
        makeTask({
            id: "T-7002",
            title: "Doing two",
            status: "doing",
            priority: 88,
            size: "M",
            created_at: epoch(3002),
            updated_at: epoch(3003),
            started_at: epoch(3002),
        }),
        makeTask({
            id: "T-7003",
            title: "Doing three",
            status: "doing",
            priority: 90,
            size: "S",
            created_at: epoch(3004),
            updated_at: epoch(3005),
            started_at: epoch(3004),
        }),
        makeTask({
            id: "T-7999",
            title: "Archived beyond page",
            status: "done",
            priority: 95,
            created_at: epoch(3990),
            updated_at: epoch(3991),
            completed_at: epoch(3991),
            archived_at: epoch(3992),
        }),
    ]
}

const longPauseReason =
    "Idle tick churn while the two-contender atomicity pass runs;\nworkers and the coordinator loop resume after the merge lands"
const longBlockedReason =
    "Parked for touch overlap: lock-admission hardening is the user-priority dependency and must merge before work resumes"

function wireLongPanelLines(harness: Harness) {
    wireFullBoard(harness, {
        status: makeStatus({
            paused: true,
            needs_tick: true,
            reasons: [],
            paused_reason: longPauseReason,
        }),
    })
    harness.engine.on("loop_status", () => ({
        ...fullLoopState,
        phase: "paused",
        paused: true,
        paused_reason: longPauseReason,
    }))
    harness.engine.on("stats", () => ({ ...fullStats, blocked_reasons: { [longBlockedReason]: 3 } }))
}

// jsdom has no terminal renderer, so each <text> node's textContent is the
// closest observable of what OpenTUI paints; styling lives in props rather
// than ANSI bytes. Measuring with displayWidth keeps the assertion honest for
// CJK/emoji and catches a regression back to UTF-16 code-unit truncation.
function textLines(container: ParentNode): string[] {
    return [...container.querySelectorAll("text")].map((node) => node.textContent ?? "")
}

// The footer is a wrapping flex row with gap 2; wrap its rendered items the
// same way at the popup content width (popup width minus border and padding).
function wrapFooterItems(items: readonly string[], width: number, gap: number): string[][] {
    const rows: string[][] = [[]]
    let used = 0
    for (const item of items) {
        const itemWidth = displayWidth(item)
        if (used > 0 && used + gap + itemWidth > width) {
            rows.push([item])
            used = itemWidth
        } else {
            rows[rows.length - 1].push(item)
            used = used > 0 ? used + gap + itemWidth : itemWidth
        }
    }
    return rows
}

function footerItems(container: ParentNode): string[] {
    const close = [...container.querySelectorAll("text")].find(
        (node) => node.textContent === "[ close ]" && node.parentElement?.textContent?.includes("↑↓ task"),
    )
    if (!close?.parentElement) throw new Error(`missing footer close action\n${text(container)}`)
    return [...close.parentElement.children].map((child) => child.textContent ?? "")
}

// A split surrogate pair is invisible to displayWidth but paints a broken
// glyph, so rendered lines must also be well formed.
function hasLoneSurrogate(value: string): boolean {
    for (let index = 0; index < value.length; index += 1) {
        const unit = value.charCodeAt(index)
        if (unit >= 0xd800 && unit <= 0xdbff) {
            const next = value.charCodeAt(index + 1)
            if (!(next >= 0xdc00 && next <= 0xdfff)) return true
            index += 1
        } else if (unit >= 0xdc00 && unit <= 0xdfff) {
            return true
        }
    }
    return false
}

afterEach(() => {
    vi.useRealTimers()
})

describe("TUI board shell (state-based render tests)", () => {
    it("renders the header, view mode, and version line", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const body = text(mounted.container)
            expect(body).toContain("Fleet board")
            expect(body).toContain("[ view: panel ]")
            expect(body).toContain("plugin 0.8.22 · engine 1.2.3 · protocol 4")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the panel stats, loop, and blocked-reason summary", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const body = text(mounted.container)
            expect(body).toContain("WIP")
            expect(body).toContain("distribution")
            expect(body).toContain("throughput 4/7d")
            expect(body).toContain("quota primary")
            expect(body).toContain("sync github/pull on")
            expect(body).toContain("needs tick: yes — ready work")
            expect(body).toContain("loop running · ticks 5")
            expect(body).toContain("blocked reasons")
        } finally {
            mounted.dispose()
        }
    })

    it("renders delivery checks with review and stack context", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, {
            status: makeStatus({
                delivery_pending: [
                    {
                        id: "T-0300",
                        title: "Ready work",
                        checks_state: "passing",
                        checks_total: 2,
                        checks_passing: 2,
                        review_state: "approved",
                        mergeable: "clean",
                    },
                    {
                        id: "T-0301",
                        title: "Pending checks",
                        base_branch: "fleet/T-0300",
                        stack_parent_id: "T-0300",
                        stack_order: 2,
                    },
                ],
            }),
        })

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const body = text(mounted.container)
            expect(body).toContain("CI T-0300 Ready work")
            expect(body).toContain("CI T-0301 Pending checks")
            expect(body).toContain("base fleet/T-0300 · stack T-0300 #2")
            expect(body).toContain("review ?")
        } finally {
            mounted.dispose()
        }
    })

    it("renders board columns, cards, metadata, and archived work", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const body = text(mounted.container)
            expect(body).toContain("T-0300  Ready work")
            expect(body).toContain("P10 · S · standard · @worker")
            expect(body).toContain("PR #9")
            expect(body).toContain("Archived work")
        } finally {
            mounted.dispose()
        }
    })

    it("renders borderless flat lanes with whole-lane sizing, bold titles, gutters, glyphs, and host tokens", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const container = mounted.container
            const lanes = [...container.querySelectorAll('[width="37"]')]
            expect(lanes.length).toBe(8)
            expect(container.querySelectorAll('[border="true"]')).toHaveLength(0)
            const backlog = findExactNth(container, "Backlog", 0)
            expect(backlog.getAttribute("fg")).toBe("#ffffff")
            expect(backlog.getAttribute("attributes")).toBe("1")
            const body = text(container)
            expect(body).toContain("▌ ○ T-0300  Ready work")
            expect(body).toContain("  ◐ T-0002  Sparse task")
            expect(body).toContain("  ⊘ T-0400  Blocked work")
            expect(body).toContain("  ● T-0500  Done work")
            expect([...container.querySelectorAll("text")].filter((node) => node.textContent === "▌ ")).toHaveLength(1)
            expect(findExactNth(container, "◐ ", 0).getAttribute("fg")).toBe("#ffff00")
            const title = findByText(container, "  Ready work")
            expect(title.getAttribute("attributes")).toBe("1")
            expect(title.getAttribute("fg")).toBe("#ffffff")
            const gutter = findExactNth(container, "▌ ", 0)
            const card = gutter.parentElement?.parentElement
            expect(card?.getAttribute("backgroundcolor")).toBe("#252a36")
            expect(findExactNth(container, "◕ ", 0).getAttribute("fg")).toBe("#00ffff")
        } finally {
            mounted.dispose()
        }
    })

    it("renders unselected wrapped card titles with weak type and muted tag chips", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, {
            tasks: [
                makeTask({ id: "T-0001", title: "Selected card", status: "ready", updated_at: "2026-01-03T00:00:00Z" }),
                makeTask({
                    id: "T-0002",
                    title: "An unselected title long enough to wrap across two lines",
                    status: "ready",
                    updated_at: "2026-01-02T00:00:00Z",
                    tags: ["other"],
                }),
            ],
        })

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const continuation = findByText(mounted.container, "long enough to wrap")
            expect(continuation.getAttribute("fg")).toBe("#888888")
            expect(continuation.getAttribute("attributes")).toBe("1")
            const tagLine = findByText(mounted.container, "  #other")
            expect(tagLine.getAttribute("fg")).toBe("#00ffff")
        } finally {
            mounted.dispose()
        }
    })

    it("renders flat detail hierarchy with a status glyph, bold wrapped header, and bold section headings", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "T-0100")
            await settle()

            // Assert
            const container = mounted.container
            const status = findByText(container, "◕ review · review 1/2 · verified (required)")
            expect(status.getAttribute("fg")).toBe("#00ffff")
            expect(findExactNth(container, "T-0100 · Populated detail", 0).getAttribute("attributes")).toBe("1")
            const metadata = findExactNth(container, "▌ Metadata", 0)
            expect(metadata.getAttribute("fg")).toBe("#ffffff")
            expect(metadata.getAttribute("attributes")).toBe("1")
        } finally {
            mounted.dispose()
        }
    })

    it("moves the board selection down with the board.down command", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.down").run()
            await settle()

            // Assert
            const container = mounted.container
            expect(text(container)).toContain("▌ ◐ T-0002  Sparse task")
            const selected = findExactNth(container, "▌ ", 0)
            expect(selected.parentElement?.parentElement?.getAttribute("backgroundcolor")).toBe("#252a36")
            expect(selected.parentElement?.parentElement?.getAttribute("border")).toBeNull()
            expect(container.querySelectorAll('[backgroundcolor="#252a36"]')).toHaveLength(1)
            expect(text(container)).toContain("owner worker · deps 1")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the popup shell and toggles between views", async () => {
        const harness = createHarness({ viewMode: "popup", width: 80, height: 30 })
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            expect(text(mounted.container)).toContain("[ view: popup ]")
            expect(text(mounted.container)).toContain("WIP 1/3")
            const popupLayers = harness.layers.filter((item) => item.priority === 50 || item.priority === 60)
            for (const item of popupLayers) item.enabled?.()
            const popupHelp = popupLayers
                .find((item) => item.priority === 50)
                ?.commands.find((item) => item.id === "oc-fleet.board.help")
            await popupHelp?.run()
            await settle()
            await command(harness, "oc-fleet.view").run()
            await settle()
            expect(text(mounted.container)).toContain("[ view: panel ]")
        } finally {
            mounted.dispose()
        }
    })

    it("renders a popup with partial status counts", async () => {
        const harness = createHarness({ viewMode: "popup" })
        wireFullBoard(harness, { status: makeStatus({ wip: undefined, counts: { backlog: 1 } }) })
        const mounted = await mount(harness)
        try {
            expect(text(mounted.container)).toContain("WIP 0/0 · ready 0 · review 0 · blocked 0 · done 0")
        } finally {
            mounted.dispose()
        }
    })

    // State-based unit test of a pure layout helper.
    it("fits the popup footer hints and close action in two wrapped rows", () => {
        // Arrange: the popup content width and flex gap the view uses at 150x45.
        const contentWidth = popupSize(150, 45).width - 4
        const gap = 2

        // Act
        const hints = tuiModule.footerHintLines("popup")

        // Assert: every hint stays intact and the close action shares the second row.
        const rows = wrapFooterItems([...hints, "[ close ]"], contentWidth, gap)
        expect(rows).toHaveLength(2)
        expect(rows[1]).toContain("[ close ]")
        expect(hints).toContain("g/f tags · /fleet restart-loop")
        expect(hints.every((hint) => displayWidth(hint) <= contentWidth)).toBe(true)
    })

    it("keeps the mouse hint in the panel footer", () => {
        // Arrange / Act
        const hints = tuiModule.footerHintLines("panel")

        // Assert
        expect(hints).toContain("l loop · c orchestrator · click/wheel work")
        expect(hints).toContain("g/f tags · /fleet restart-loop")
    })

    // Collaboration test through the TUI composition root.
    it("renders the popup footer in two rows without wrapping the close action", async () => {
        // Arrange
        const harness = createHarness({ viewMode: "popup", width: 150, height: 45 })
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const rendered = text(mounted.container)
            const contentWidth = popupSize(150, 45).width - 4
            const items = footerItems(mounted.container)
            const rows = wrapFooterItems(items, contentWidth, 2)
            expect(rows).toHaveLength(2)
            expect(rows[1]).toContain("[ close ]")
            expect(rendered).toContain("[ tags ]")
            expect(items).toContain("g/f tags · /fleet restart-loop")
            expect(items).toContain("t tick · p pause/resume · s sort · d direction · y link sorts")
            expect(items).toContain("l loop · c orchestrator")
            expect(items.every((item) => displayWidth(item) <= contentWidth)).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("renders fleet-missing guidance when the engine has no board", async () => {
        const harness = createHarness({ withLocation: false, withFeedback: "missing", withBackground: false })
        harness.engine.on("list", () => {
            throw new Error("fleet is not initialized")
        })
        harness.engine.on("status", () => makeStatus())
        harness.engine.on("loop", () => fullLoop)
        const mounted = await mount(harness)
        try {
            expect(text(mounted.container)).toContain("No Fleet board in this workspace")
            expect(text(mounted.container)).toContain("/workspace/repo")
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()
        } finally {
            mounted.dispose()
        }
    })

    it("renders engine errors with a retry action", async () => {
        const harness = createHarness()
        harness.engine.on("list", () => {
            throw new Error("engine exploded")
        })
        harness.engine.on("status", () => {
            throw new Error("status exploded")
        })
        harness.engine.on("loop", () => {
            throw new Error("loop exploded")
        })
        const mounted = await mount(harness)
        try {
            expect(text(mounted.container)).toContain("engine exploded")
            expect(text(mounted.container)).toContain("[ retry ]")
        } finally {
            mounted.dispose()
        }
    })

    it("renders In progress cards and counts that sit beyond the first list page", async () => {
        // Arrange
        const harness = createHarness()
        wirePaginatedBoard(harness, () => pagedBoardTasks())

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            expect(laneHeader(mounted.container, "In progress")).toContain("Last changed3")
            const doing = laneText(mounted.container, "In progress")
            expect(doing).toContain("T-7001  Doing one")
            expect(doing).toContain("T-7002  Doing two")
            expect(doing).toContain("T-7003  Doing three")
            expect(doing).not.toContain("T-6000")
            expect(laneText(mounted.container, "Archived")).toContain("T-7999  Archived beyond page")
            expect(text(mounted.container)).not.toContain("[ more ·")
        } finally {
            mounted.dispose()
        }
    })

    it("updates In progress cards and counts after a status change and silent refresh", async () => {
        // Arrange
        vi.useFakeTimers()
        const harness = createHarness()
        const tasks = pagedBoardTasks()
        wirePaginatedBoard(harness, () => tasks)
        const mounted = await mount(harness)
        const epoch = (seconds: number) => new Date(Date.UTC(2026, 0, 1, 0, 0, seconds)).toISOString()
        const replace = (id: string, patch: Partial<BoardTask>) => {
            const index = tasks.findIndex((item) => item.id === id)
            tasks[index] = { ...tasks[index], ...patch }
        }
        const moved = tasks.findIndex((item) => item.id === "T-6001")
        tasks[moved] = {
            ...tasks[moved],
            status: "doing",
            started_at: epoch(4000),
            updated_at: epoch(4000),
        }
        replace("T-7001", { status: "done", completed_at: epoch(4101), updated_at: epoch(4101) })
        replace("T-7002", { status: "done", completed_at: epoch(4102), updated_at: epoch(4102) })

        try {
            // Act
            await vi.advanceTimersByTimeAsync(3000)
            await settle()

            // Assert
            expect(laneHeader(mounted.container, "In progress")).toContain("Last changed2")
            const doing = laneText(mounted.container, "In progress")
            expect(doing).toContain("T-6001  Task 1")
            expect(doing).toContain("T-7003  Doing three")
            expect(doing).not.toContain("T-7001")
            expect(doing).not.toContain("T-7002")
            const done = laneText(mounted.container, "Done")
            expect(done).toContain("T-7001  Doing one")
            expect(done).toContain("T-7002  Doing two")
        } finally {
            mounted.dispose()
            vi.useRealTimers()
        }
    })
})

describe("TUI detail view (state-based render tests)", () => {
    it("renders every detail section and walks the back trail", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            press(mounted.container, "T-0100")
            await settle()
            const body = text(mounted.container)
            expect(body).toContain("T-0100 · Populated detail")
            expect(body).toContain("review · review 1/2 · verified (required)")
            expect(body).toContain("Metadata")
            expect(body).toContain("Blocked reason")
            expect(body).toContain("Acceptance criteria")
            expect(body).toContain("Checkpoint")
            expect(body).toContain("Description")
            expect(body).toContain("Dependencies")
            expect(body).toContain("Children")
            expect(body).toContain("Reviews")
            expect(body).toContain("Verification")
            expect(body).toContain("Delivery")
            expect(body).toContain("base fleet/T-0001 · stack T-0001 #2")
            expect(body).toContain("Remote sync")
            press(mounted.container, "  T-0002 [ open ]")
            await settle()
            expect(text(mounted.container)).toContain("T-0002 · Sparse task")
            await command(harness, "oc-fleet.detail.back").run()
            await settle()
            expect(text(mounted.container)).toContain("T-0100 · Populated detail")
        } finally {
            mounted.dispose()
        }
    })

    it("renders a detail with missing theme feedback", async () => {
        const harness = createHarness({ withFeedback: "missing" })
        wireFullBoard(harness, { tasks: [fullTask] })
        const mounted = await mount(harness)
        try {
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(text(mounted.container)).toContain("T-0100 · Populated detail")
            expect(text(mounted.container)).toContain("must pass")
        } finally {
            mounted.dispose()
        }
    })

    it("renders a sparse detail without optional sections", async () => {
        const harness = createHarness({ withFeedback: "empty" })
        wireFullBoard(harness, { tasks: [sparseTask] })
        const mounted = await mount(harness)
        try {
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            const body = text(mounted.container)
            expect(body).toContain("T-0002 · Sparse task")
            expect(body).toContain("doing · review 0/0")
            expect(body).not.toContain("Blocked reason")
            expect(body).not.toContain("Acceptance criteria")
        } finally {
            mounted.dispose()
        }
    })

    it("renders a single-root delivery without stack context", async () => {
        const harness = createHarness()
        const task = makeTask({
            id: "T-0700",
            title: "Single root",
            status: "review",
            delivery: { base_branch: "main", pull_request_number: 11 },
        })
        wireFullBoard(harness, { tasks: [task] })
        const mounted = await mount(harness)
        try {
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            const body = text(mounted.container)
            expect(body).toContain("#11")
            expect(body).not.toContain("· stack ")
        } finally {
            mounted.dispose()
        }
    })

    it("renders placeholders when a stacked delivery is missing base and order", async () => {
        const harness = createHarness()
        const task = makeTask({
            id: "T-0800",
            title: "Partial stack",
            status: "review",
            delivery: { stack_parent_id: "T-0001", pull_request_number: 12 },
        })
        wireFullBoard(harness, { tasks: [task] })
        const mounted = await mount(harness)
        try {
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(text(mounted.container)).toContain("base ? · stack T-0001 #?")
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI detail attachment dialogs (collaboration tests)", () => {
    // Collaboration tests between the DetailView attachment controls, the
    // attachment handler, and the host dialog port.
    const detailAttachment: AttachmentMetadata = {
        id: "A-0200",
        task_id: "T-0200",
        original_file_name: "diagram.png",
        display_name: "diagram.png",
        media_type: "image/png",
        byte_size: 2048,
        sha256: "abc123",
        created_at: "2026-01-03T00:00:00Z",
        storage_path: "attachments/T-0200/A-0200",
    }
    const attachmentTask = {
        ...makeTask({ id: "T-0200", title: "Attachment task" }),
        attachments: [detailAttachment],
        attachment_count: 1,
    }

    async function mountAttachmentDetail() {
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [attachmentTask] })
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        return { harness, mounted }
    }

    it("does not open the remove-attachment confirm dialog on mouse press alone", async () => {
        // Arrange
        const { harness, mounted } = await mountAttachmentDetail()

        try {
            // Act
            pressOnly(mounted.container, "[ remove ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 60).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens the remove-attachment confirm dialog on release and keeps it open after a full click", async () => {
        // Arrange
        const { harness, mounted } = await mountAttachmentDetail()
        harness.dialogs.queue.confirms.push(true)
        harness.dialogs.gate()

        try {
            // Act
            click(mounted.container, "[ remove ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("confirm")
            expect(call?.options).toMatchObject({
                title: "Remove attachment",
                message: "Remove diagram.png?",
            })
            expect(layer(harness, 60).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("does not open the add-attachment prompt on mouse press alone", async () => {
        // Arrange
        const { harness, mounted } = await mountAttachmentDetail()

        try {
            // Act
            pressOnly(mounted.container, "[ add attachment ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 60).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens the add-attachment prompt on release and keeps it open after a full click", async () => {
        // Arrange
        const { harness, mounted } = await mountAttachmentDetail()
        harness.dialogs.queue.prompts.push(undefined)
        harness.dialogs.gate()

        try {
            // Act
            click(mounted.container, "[ add attachment ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("prompt")
            expect(call?.options).toMatchObject({
                title: "Attachment path",
                placeholder: "/path/to/file",
            })
            expect(layer(harness, 60).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("renders attachment metadata, count, and stored path in the full host detail", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [attachmentTask] })
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("Attachments (1)")
            expect(text(mounted.container)).toContain("diagram.png")
            expect(text(mounted.container)).toContain("attachments/T-0200/A-0200")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the empty attachment state in the full host detail", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [makeTask({ id: "T-0201", title: "Plain task" })] })
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("Attachments (0)")
            expect(text(mounted.container)).toContain("no attachments")
        } finally {
            mounted.dispose()
        }
    })

    it("dispatches open from the detail attachment mouse control", async () => {
        // Arrange
        const { harness, mounted } = await mountAttachmentDetail()
        harness.engine.on("open_attachment", () => ({}))

        try {
            // Act
            clickNthExact(mounted.container, "  [ open ]", 0)
            await settle()

            // Assert
            expect(harness.engine.calls.find((call) => call.method === "open_attachment")?.params).toEqual({
                id: "T-0200",
                attachment_id: "A-0200",
            })
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI board interaction wiring", () => {
    it("drives the board and detail keymaps and click targets", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: true, session: "s-tick" }))
        harness.engine.on("pause", () => ({ paused: true, session: "s-loop" }))
        const mounted = await mount(harness)
        try {
            expect(layer(harness, 50).enabled?.()).toBe(true)
            expect(layer(harness, 60).enabled?.()).toBe(false)

            await command(harness, "oc-fleet.board.down").run()
            await command(harness, "oc-fleet.board.up").run()
            await command(harness, "oc-fleet.board.left").run()
            await command(harness, "oc-fleet.board.right").run()
            await command(harness, "oc-fleet.board.actions").run()
            harness.dialogs.queue.selects.push(undefined)
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(layer(harness, 60).enabled?.()).toBe(true)
            expect(layer(harness, 50).enabled?.()).toBe(false)

            await command(harness, "oc-fleet.detail.up").run()
            await command(harness, "oc-fleet.detail.down").run()
            await command(harness, "oc-fleet.detail.pageup").run()
            await command(harness, "oc-fleet.detail.pagedown").run()
            harness.dialogs.queue.selects.push(undefined)
            await command(harness, "oc-fleet.detail.actions").run()
            await command(harness, "oc-fleet.detail.back-b").run()
            await settle()
            expect(layer(harness, 50).enabled?.()).toBe(true)

            await command(harness, "oc-fleet.board.open").run()
            await settle()
            await command(harness, "oc-fleet.detail.backspace").run()
            await settle()
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            await command(harness, "oc-fleet.detail.back").run()
            await settle()

            harness.dialogs.gate()
            const pendingFilter = command(harness, "oc-fleet.board.filter").run()
            await settle()
            expect(layer(harness, 50).enabled?.()).toBe(false)
            harness.dialogs.release()
            await pendingFilter
            await settle()

            harness.dialogs.queue.prompts.push("Populated")
            await command(harness, "oc-fleet.board.filter").run()
            await settle()
            expect(text(mounted.container)).toContain("[ filter: Populated ]")
            harness.dialogs.queue.prompts.push("")
            await command(harness, "oc-fleet.board.filter").run()
            await settle()

            await command(harness, "oc-fleet.board.refresh").run()
            await command(harness, "oc-fleet.board.view").run()
            await command(harness, "oc-fleet.board.help").run()
            await command(harness, "oc-fleet.board.close").run()
            await settle()
        } finally {
            mounted.dispose()
        }
    })

    it("shows tag chips on cards and filters by board and lane tags without engine writes", async () => {
        const harness = createHarness()
        wireFullBoard(harness, {
            tasks: [
                makeTask({ id: "T-0001", title: "Tagged card", tags: ["ui", "core", "docs", "extra", "more", "six"] }),
                makeTask({ id: "T-0002", title: "Plain card" }),
            ],
        })
        const mounted = await mount(harness)
        try {
            harness.setRoute({ type: "home" })
            await settle()
            expect(text(mounted.container)).toContain("#ui #core #docs #extra #more #six")

            harness.dialogs.queue.prompts.push("#UI")
            await command(harness, "oc-fleet.board.tags").run()
            await settle()
            expect(text(mounted.container)).toContain("[ tags: #ui ]")
            expect(text(mounted.container)).not.toContain("Plain card")

            harness.dialogs.queue.prompts.push("core")
            await command(harness, "oc-fleet.board.lane-tags").run()
            await settle()
            expect(text(mounted.container)).toContain("Tagged card")

            harness.dialogs.queue.prompts.push("")
            press(mounted.container, "[ tags: #ui ]")
            await settle()
            expect(harness.engine.calls.map((call) => call.method)).not.toContain("refine")
        } finally {
            mounted.dispose()
        }
    })

    it("starts a tick from the header mouse control", async () => {
        // Arrange
        const harness = createHarness({ route: { type: "home" } })
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: true, session: "s-tick" }))
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ tick ]")
            await settle()

            // Assert
            expect(harness.toasts.map((toast) => toast.message)).toContain("tick started")
        } finally {
            mounted.dispose()
        }
    })

    it("refreshes the board from the header mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        const listCalls = harness.engine.calls.filter((call) => call.method === "list").length
        try {
            // Act
            press(mounted.container, "[ refresh ]")
            await settle()

            // Assert
            expect(harness.engine.calls.filter((call) => call.method === "list").length).toBeGreaterThan(listCalls)
        } finally {
            mounted.dispose()
        }
    })

    it("pauses auto-ticks from the header mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("pause", () => ({ paused: true, session: "s-loop" }))
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ pause ]")
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "pause")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens task actions from the board mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.queue.selects.push(undefined)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ actions ]")
            await settle()

            // Assert
            const titles = harness.dialogs.calls
                .filter((call) => call.kind === "select")
                .map((call) => call.options.title)
            expect(titles).toContain("T-0300 · Ready work")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the filter prompt from the board mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.queue.prompts.push(undefined)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ filter ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls.some((call) => call.kind === "prompt")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens fleet actions from the board mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.queue.selects.push(undefined)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ fleet actions ]")
            await settle()

            // Assert
            const titles = harness.dialogs.calls
                .filter((call) => call.kind === "select")
                .map((call) => call.options.title)
            expect(titles).toContain("Fleet action group")
        } finally {
            mounted.dispose()
        }
    })

    it("adds a rule from the fleet actions mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("rule_add", () => ({ id: "R-1" }))
        harness.dialogs.queue.selects.push("rules", "add", "requirement", "must")
        harness.dialogs.queue.prompts.push("Rule title", "Rule text")
        const mounted = await mount(harness)
        const listCalls = harness.engine.calls.filter((call) => call.method === "list").length
        try {
            // Act
            press(mounted.container, "[ fleet actions ]")
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "rule_add")).toBe(true)
            expect(harness.engine.calls.filter((call) => call.method === "list").length).toBeGreaterThan(listCalls)
        } finally {
            mounted.dispose()
        }
    })

    it("opens a task detail from the board card mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "T-0100")
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("T-0100 · Populated detail")
        } finally {
            mounted.dispose()
        }
    })

    it("closes a task detail with the back mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        try {
            // Act
            press(mounted.container, "[ ← back ]")
            await settle()

            // Assert
            expect(text(mounted.container)).not.toContain("T-0100 · Populated detail")
        } finally {
            mounted.dispose()
        }
    })

    it("opens detail actions from the detail header mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        harness.dialogs.queue.selects.push(undefined)
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        try {
            // Act
            press(mounted.container, "[ actions ]")
            await settle()

            // Assert
            const titles = harness.dialogs.calls
                .filter((call) => call.kind === "select")
                .map((call) => call.options.title)
            expect(titles).toContain("T-0100 · Populated detail")
        } finally {
            mounted.dispose()
        }
    })

    it("opens a parent detail from the detail metadata mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        try {
            // Act
            press(mounted.container, "T-0001 [ open ]")
            await settle()

            // Assert
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toContain("T-0001")
        } finally {
            mounted.dispose()
        }
    })

    it("opens a child detail from the detail children mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        try {
            // Act
            press(mounted.container, "T-0101 Child task")
            await settle()

            // Assert
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toContain("T-0101")
        } finally {
            mounted.dispose()
        }
    })

    it("opens a dependency detail from the detail dependencies mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        harness.engine.on("show", (params) => (params?.id === "T-0002" ? sparseTask : fullTask))
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        try {
            // Act
            press(mounted.container, "  T-0002 [ open ]")
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("T-0002 · Sparse task")
        } finally {
            mounted.dispose()
        }
    })

    it("returns from a dependency detail with the detail back command", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [fullTask] })
        harness.engine.on("show", (params) => (params?.id === "T-0002" ? sparseTask : fullTask))
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        press(mounted.container, "  T-0002 [ open ]")
        await settle()
        try {
            // Act
            await command(harness, "oc-fleet.detail.back").run()
            await settle()

            // Assert
            expect(text(mounted.container)).not.toContain("T-0002 · Sparse task")
        } finally {
            mounted.dispose()
        }
    })

    it("toggles the board view from the header mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ view: panel ]")
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("[ view: popup ]")
        } finally {
            mounted.dispose()
        }
    })

    it("closes the panel from the close mouse control", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ close ]")

            // Assert
            expect(mounted.panel.close).toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("renders the pause reason in the header, tick line, and loop line", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, {
            status: makeStatus({
                paused: true,
                needs_tick: true,
                reasons: [],
                paused_reason: "maintenance",
            }),
        })
        harness.engine.on("loop_status", () => ({ ...fullLoopState, paused: true, paused_reason: "maintenance" }))

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const body = text(mounted.container)
            expect(body).toContain("PAUSED · maintenance")
            expect(body).toContain("needs tick: suppressed (paused: maintenance)")
            expect(body).toContain("paused: maintenance")
        } finally {
            mounted.dispose()
        }
    })

    it("renders paused, idle, and minimal board state", async () => {
        const paused = createHarness()
        let status = makeStatus({ paused: true, needs_tick: true, reasons: [] })
        wireFullBoard(paused, { status })
        const pausedMount = await mount(paused)
        try {
            expect(text(pausedMount.container)).toContain("PAUSED")
            expect(text(pausedMount.container)).toContain("[ resume ]")
            expect(text(pausedMount.container)).toContain("needs tick: suppressed (paused)")
            press(pausedMount.container, "[ resume ]")
            await settle()
        } finally {
            pausedMount.dispose()
        }

        const pausedQueued = createHarness()
        status = makeStatus({ paused: true, needs_tick: true, reasons: ["queued tick"] })
        wireFullBoard(pausedQueued, { status })
        const pausedQueuedMount = await mount(pausedQueued)
        try {
            expect(text(pausedQueuedMount.container)).toContain("needs tick: suppressed (paused) — queued tick")
        } finally {
            pausedQueuedMount.dispose()
        }

        const idle = createHarness()
        status = makeStatus({ paused: false, needs_tick: false, reasons: [] })
        wireFullBoard(idle, { status })
        const idleMount = await mount(idle)
        try {
            expect(text(idleMount.container)).toContain("needs tick: no")
            press(idleMount.container, "[ refresh ]")
            await settle()
        } finally {
            idleMount.dispose()
        }

        const idleQueued = createHarness()
        status = makeStatus({ paused: false, needs_tick: false, reasons: ["queued tick"] })
        wireFullBoard(idleQueued, { status })
        const idleQueuedMount = await mount(idleQueued)
        try {
            expect(text(idleQueuedMount.container)).toContain("needs tick: no — queued tick")
        } finally {
            idleQueuedMount.dispose()
        }

        const readyNow = createHarness()
        status = makeStatus({ paused: false, needs_tick: true, reasons: [] })
        wireFullBoard(readyNow, { status })
        const readyNowMount = await mount(readyNow)
        try {
            expect(text(readyNowMount.container)).toContain("needs tick: yes")
        } finally {
            readyNowMount.dispose()
        }

        const minimal = createHarness({ withFeedback: "missing" })
        minimal.engine.on("list", () => [])
        minimal.engine.on("status", () => makeStatus({ counts: {}, wip: undefined, reasons: [], delivery_pending: [] }))
        minimal.engine.on("loop", () => undefined)
        minimal.engine.on("stats", () => ({ ...fullStats, blocked_reasons: {} }))
        const minimalMount = await mount(minimal)
        try {
            const body = text(minimalMount.container)
            expect(body).toContain("WIP")
            expect(body).toContain("capacity unknown")
            expect(body).not.toContain("blocked reasons")
            expect(textLines(minimalMount.container).some((line) => line.startsWith("loop "))).toBe(false)
        } finally {
            minimalMount.dispose()
        }
    })

    it("re-renders when the board data changes", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            harness.engine.on("list", () => [
                { ...boardTasks[0], title: "Updated ready", status: "blocked", blocked_reason: "waiting" },
            ])
            harness.engine.on("status", () =>
                makeStatus({
                    paused: true,
                    needs_tick: true,
                    reasons: ["queued tick"],
                    counts: { backlog: 2, ready: 0, doing: 0, review: 0, blocked: 1, done: 0, cancelled: 0 },
                    wip: { doing: 0, max: 5, review: 0, load: 0, max_load: 5, mode: "manual" },
                    capacity: { reason: "busy" },
                }),
            )
            harness.engine.on("stats", () => ({ ...fullStats, blocked_reasons: {} }))
            harness.engine.on("loop", () => ({ ...fullLoop, running: false, paused: true, ticks: 9 }))
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()
            const body = text(mounted.container)
            expect(body).toContain("Updated ready")
            expect(body).toContain("PAUSED")
            expect(body).toContain("needs tick: suppressed (paused) — queued tick")
            expect(body).toContain("busy")
            expect(body).toContain("WIP ░░░░░░░░░░ 0/5")
            expect(body).not.toContain("blocked reasons")

            const added = { ...sparseTask, id: "T-0700", title: "New card", status: "ready" as const, owner: undefined }
            harness.engine.on("list", () => [added, ...boardTasks])
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()
            expect(text(mounted.container)).toContain("T-0700  New card")
        } finally {
            mounted.dispose()
        }
    })

    it("shows a loading state before the first refresh resolves", async () => {
        const harness = createHarness()
        harness.engine.on("list", () => new Promise(() => {}))
        harness.engine.on("status", () => new Promise(() => {}))
        harness.engine.on("loop", () => new Promise(() => {}))
        const mounted = await mount(harness, {}, { settle: false })
        try {
            await settle()
            expect(text(mounted.container)).toContain("loading…")
            expect(text(mounted.container)).not.toContain("WIP")
        } finally {
            mounted.dispose()
        }
    })

    it("refreshes on the timer until the board goes missing", async () => {
        vi.useFakeTimers()
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            const before = harness.engine.calls.filter((call) => call.method === "list").length
            await vi.advanceTimersByTimeAsync(3000)
            await settle()
            const after = harness.engine.calls.filter((call) => call.method === "list").length
            expect(after).toBeGreaterThan(before)

            harness.engine.on("list", () => {
                throw new Error("fleet is not initialized")
            })
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()
            expect(text(mounted.container)).toContain("No Fleet board in this workspace")
            const missing = harness.engine.calls.filter((call) => call.method === "list").length
            await vi.advanceTimersByTimeAsync(3000)
            await settle()
            expect(harness.engine.calls.filter((call) => call.method === "list").length).toBe(missing)
        } finally {
            mounted.dispose()
        }
    })

    it("hides every keymap when the panel is not focused", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness, { focused: false })
        try {
            expect(layer(harness, 50).enabled?.()).toBe(false)
            expect(layer(harness, 60).enabled?.()).toBe(false)
        } finally {
            mounted.dispose()
        }
    })
    it("opens loop sessions and falls back when focus is denied", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: true, session: "s-tick" }))
        const mounted = await mount(harness)
        try {
            expect(text(mounted.container)).toContain("Fleet loop (running)")
            press(mounted.container, "Fleet loop (running)")
            await settle()
            expect(harness.focusCalls).toContain("s-loop")

            harness.setFocusResult(false)
            press(mounted.container, "Fleet loop (running)")
            await settle()
            press(mounted.container, "[ tick ]")
            await settle()
            expect(harness.navigations).toContainEqual({ type: "session", sessionID: "s-loop" })
            expect(harness.navigations).toContainEqual({ type: "session", sessionID: "s-tick" })
        } finally {
            mounted.dispose()
        }
    })

    it("renders the Open orchestrator action outside the loop session", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            const view = text(mounted.container)

            // Assert
            expect(view).toContain("Open orchestrator  [ open ]")
            expect(view).not.toContain("Return to orchestrator")
        } finally {
            mounted.dispose()
        }
    })

    it("focuses the orchestrator parent from the Open orchestrator action", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "Open orchestrator")
            await settle()

            // Assert
            expect(harness.focusCalls).toContain("s-parent")
        } finally {
            mounted.dispose()
        }
    })

    it("falls back to navigating when focus is denied from the Open orchestrator action", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.setFocusResult(false)
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "Open orchestrator")
            await settle()

            // Assert
            expect(harness.navigations).toContainEqual({ type: "session", sessionID: "s-parent" })
        } finally {
            mounted.dispose()
        }
    })

    it("labels the orchestrator action as Return to orchestrator inside the loop session", async () => {
        // Arrange
        const loopSession = createHarness({ route: { type: "session", sessionID: "s-loop" } })
        wireFullBoard(loopSession)
        const insideLoop = await mount(loopSession)
        try {
            // Act
            const view = text(insideLoop.container)

            // Assert
            expect(view).toContain("Return to orchestrator  [ open ]")
            expect(view).not.toContain("Open orchestrator")
        } finally {
            insideLoop.dispose()
        }
    })

    it("focuses the orchestrator parent from the Return to orchestrator action", async () => {
        // Arrange
        const loopSession = createHarness({ route: { type: "session", sessionID: "s-loop" } })
        wireFullBoard(loopSession)
        const insideLoop = await mount(loopSession)
        try {
            // Act
            press(insideLoop.container, "Return to orchestrator")
            await settle()

            // Assert
            expect(loopSession.focusCalls).toContain("s-parent")
        } finally {
            insideLoop.dispose()
        }
    })

    it("hides the orchestrator action inside the orchestrator session", async () => {
        // Arrange
        const orchestratorSession = createHarness({ route: { type: "session", sessionID: "s-parent" } })
        wireFullBoard(orchestratorSession)
        const insideOrchestrator = await mount(orchestratorSession)
        try {
            // Act
            const view = text(insideOrchestrator.container)

            // Assert
            expect(view).not.toContain("Open orchestrator")
            expect(view).not.toContain("Return to orchestrator")
        } finally {
            insideOrchestrator.dispose()
        }
    })

    it("keeps board actions inert when the lane has no selected task", async () => {
        const harness = createHarness()
        harness.engine.on("list", () => [])
        harness.engine.on("status", () => makeStatus({ counts: {}, delivery_pending: [] }))
        harness.engine.on("loop", () => undefined)
        harness.engine.on("stats", () => fullStats)
        const mounted = await mount(harness)
        try {
            await command(harness, "oc-fleet.board.open").run()
            await command(harness, "oc-fleet.board.actions").run()
            press(mounted.container, "[ actions ]")
            await settle()
            expect(harness.engine.calls.filter((call) => call.method === "show")).toHaveLength(0)
            expect(harness.dialogs.calls).toHaveLength(0)
        } finally {
            mounted.dispose()
        }
    })

    it("runs task actions and handles refresh removal", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("claim", () => ({}))
        const mounted = await mount(harness)
        try {
            press(mounted.container, "T-0100")
            await settle()
            harness.dialogs.queue.selects.push("show")
            press(mounted.container, "[ actions ]")
            await settle()

            await command(harness, "oc-fleet.detail.back").run()
            await settle()
            harness.dialogs.queue.selects.push("claim")
            harness.dialogs.queue.prompts.push("tui")
            press(mounted.container, "[ actions ]")
            await settle()
            expect(text(mounted.container)).toContain("T-0100 · Populated detail")

            await command(harness, "oc-fleet.detail.back").run()
            await settle()
            harness.engine.on("list", () => [])
            harness.dialogs.queue.selects.push("claim")
            harness.dialogs.queue.prompts.push("tui")
            press(mounted.container, "[ actions ]")
            await settle()
            expect(text(mounted.container)).not.toContain("T-0100 · Populated detail")
        } finally {
            mounted.dispose()
        }
    })

    it("targets the selected card when actions is clicked after focusing an empty lane", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            pressExact(mounted.container, "Backlog")
            await settle()

            // Act
            press(mounted.container, "[ actions ]")
            await settle()

            // Assert
            const titles = harness.dialogs.calls
                .filter((call) => call.kind === "select")
                .map((call) => call.options.title)
            expect(titles).toEqual(["T-0300 · Ready work"])
        } finally {
            mounted.dispose()
        }
    })

    it("targets the selected card when actions is clicked after focusing another populated lane", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            pressExact(mounted.container, "Done")
            await settle()

            // Act
            press(mounted.container, "[ actions ]")
            await settle()

            // Assert
            const titles = harness.dialogs.calls
                .filter((call) => call.kind === "select")
                .map((call) => call.options.title)
            expect(titles).toEqual(["T-0300 · Ready work"])
        } finally {
            mounted.dispose()
        }
    })

    it("focuses lanes from the column header", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            pressExact(mounted.container, "Ready")
            await settle()
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toEqual(["T-0300"])

            await command(harness, "oc-fleet.detail.back").run()
            await settle()
            pressExact(mounted.container, "Archived")
            await settle()
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toEqual(["T-0300", "T-0600"])
        } finally {
            mounted.dispose()
        }
    })

    it("handles missing-board actions and error retry", async () => {
        const missing = createHarness()
        missing.engine.on("list", () => {
            throw new Error("fleet is not initialized")
        })
        const missingMount = await mount(missing)
        try {
            press(missingMount.container, "[ check again ]")
            await settle()
            press(missingMount.container, "[ close ]")
            expect(missingMount.panel.close).toHaveBeenCalled()
        } finally {
            missingMount.dispose()
        }

        const broken = createHarness()
        broken.engine.on("list", () => {
            throw new Error("list exploded")
        })
        broken.engine.on("status", () => {
            throw new Error("status exploded")
        })
        broken.engine.on("loop", () => {
            throw new Error("loop exploded")
        })
        const brokenMount = await mount(broken)
        try {
            press(brokenMount.container, "[ retry ]")
            await settle()
        } finally {
            brokenMount.dispose()
        }
    })

    it("renders a background-less popup and covers the location fallback", async () => {
        const popup = createHarness({ viewMode: "popup", withBackground: false })
        wireFullBoard(popup)
        const popupMount = await mount(popup)
        try {
            expect(text(popupMount.container)).toContain("[ view: popup ]")
        } finally {
            popupMount.dispose()
        }

        const fallback = createHarness({ withLocation: false })
        fallback.engine.on("tick", () => ({ started: false, reason: "nothing to do" }))
        await plugin.setup(fallback.context)
        await command(fallback, "oc-fleet.open").run()
        expect(fallback.opens).toHaveLength(1)
        await command(fallback, "oc-fleet.run").run()
        expect(fallback.engine.calls.some((call) => call.method === "tick")).toBe(true)
        expect(fallback.toasts.at(-1)?.message).toBe("nothing to do")
    })
})

describe("TUI dialog triggers on mouse release (collaboration tests)", () => {
    it("does not open board actions on mouse press alone", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            pressOnly(mounted.container, "[ actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 50).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the board actions dialog open after a full mouse press and release", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.gate()
        const mounted = await mount(harness)
        try {
            // Act
            click(mounted.container, "[ actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("select")
            expect(call?.options.title).toBe("T-0300 · Ready work")
            expect(layer(harness, 50).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("does not open detail actions on mouse press alone", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            press(mounted.container, "T-0100")
            await settle()

            // Act
            pressOnly(mounted.container, "[ actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 60).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the detail actions dialog open after a full mouse press and release", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            press(mounted.container, "T-0100")
            await settle()
            harness.dialogs.gate()

            // Act
            click(mounted.container, "[ actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("select")
            expect(call?.options.title).toBe("T-0100 · Populated detail")
            expect(layer(harness, 60).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("does not open the filter prompt on mouse press alone", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            pressOnly(mounted.container, "[ filter ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 50).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the filter prompt open after a full mouse press and release", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.gate()
        const mounted = await mount(harness)
        try {
            // Act
            click(mounted.container, "[ filter ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("prompt")
            expect(call?.options.title).toBe("Filter tasks")
            expect(layer(harness, 50).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("does not open the fleet actions dialog on mouse press alone", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)
        try {
            // Act
            pressOnly(mounted.container, "[ fleet actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 50).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the fleet actions dialog open after a full mouse press and release", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.gate()
        const mounted = await mount(harness)
        try {
            // Act
            click(mounted.container, "[ fleet actions ]")
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(1)
            const call = harness.dialogs.calls[0]
            expect(call?.kind).toBe("select")
            expect(call?.options.title).toBe("Fleet action group")
            expect(layer(harness, 50).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })
})

describe("TUI host wiring (collaboration tests)", () => {
    it("initializes through the direct port when the home route has no session RPC", async () => {
        const initDirect = vi.fn(async () => ({}))
        const call = vi.fn(async () => {
            throw new Error("RPC call failed")
        })
        const toasts: ToastCall[] = []
        const actions = createFleetActions(
            createActionPorts({
                routeIsSession: () => false,
                call,
                initDirect,
                toast: (text, variant) => {
                    toasts.push({ message: text, variant })
                },
            }),
        )

        await actions.init()

        expect(initDirect).toHaveBeenCalledTimes(1)
        expect(call).not.toHaveBeenCalled()
        expect(toasts).toContainEqual({ message: "Fleet initialized.", variant: undefined })
        expect(toasts.some((toast) => toast.variant === "error")).toBe(false)
        expect(toasts.some((toast) => toast.message.includes("RPC call failed"))).toBe(false)
        expect(toasts.some((toast) => toast.message.includes("Open a session first"))).toBe(false)
    })

    it("calls the engine directly from the home route when session RPC fails", async () => {
        const harness = createHarness({ route: { type: "home" } })
        harness.engine.on("init", () => {
            throw new Error("RPC call failed")
        })
        directEngine.calls.length = 0
        directEngine.roots.length = 0
        await plugin.setup(harness.context)

        await command(harness, "oc-fleet.init").run()

        expect(directEngine.roots).toEqual(["/sessions/repo"])
        expect(directEngine.calls).toEqual([{ method: "init", params: {}, root: "/sessions/repo" }])
        expect(harness.engine.calls.some((call) => call.method === "init")).toBe(false)
        expect(harness.toasts).toContainEqual({ message: "Fleet initialized.", variant: "success" })
        expect(harness.toasts.some((toast) => toast.variant === "error")).toBe(false)
        expect(harness.toasts.some((toast) => toast.message.includes("Open a session first"))).toBe(false)
        expect(harness.opens).toHaveLength(0)
    })

    it("keeps in-session init on the session RPC", async () => {
        const harness = createHarness()
        harness.engine.on("init", () => ({}))
        directEngine.calls.length = 0
        await plugin.setup(harness.context)

        await command(harness, "oc-fleet.init").run()

        expect(harness.engine.calls.filter((call) => call.method === "init")).toHaveLength(1)
        expect(directEngine.calls).toHaveLength(0)
        expect(harness.toasts).toContainEqual({ message: "Fleet initialized.", variant: "success" })
        expect(harness.opens).toHaveLength(1)
    })

    it("routes every palette command through the host ports", async () => {
        const harness = createHarness()
        wireFullBoard(harness)
        const errors = vi.spyOn(console, "error").mockImplementation(() => {})
        harness.engine.on("init", () => ({}))
        harness.engine.on("add", () => ({ id: "T-9000", status: "backlog" }))
        harness.engine.on("rule_add", () => ({ id: "R-9000" }))
        harness.engine.on("pause", () => ({ paused: true, session: "s-loop" }))
        harness.engine.on("resume", () => ({ paused: false }))
        await plugin.setup(harness.context)
        try {
            await command(harness, "oc-fleet.open").run(undefined)
            expect(harness.opens).toHaveLength(1)

            harness.engine.on("tick", () => ({ started: false, reason: "no work" }))
            harness.setRoute({ type: "home" })
            await command(harness, "oc-fleet.open").run(undefined)
            await command(harness, "oc-fleet.run").run()
            harness.setRoute({ type: "session", sessionID: "s-current" })
            harness.setPanelOpen(false)
            await command(harness, "oc-fleet.open").run(undefined)
            harness.setPanelOpen(true)

            await command(harness, "oc-fleet.view").run()
            expect(harness.closeCount()).toBeGreaterThan(0)

            harness.dialogs.queue.prompts.push("New task", "Acceptance")
            await command(harness, "oc-fleet.add").run()

            harness.engine.on("tick", () => ({ started: true, session: "s-tick" }))
            await command(harness, "oc-fleet.run").run()
            harness.engine.on("tick", () => ({ started: false, reason: "nothing to do" }))
            await command(harness, "oc-fleet.run").run()

            await command(harness, "oc-fleet.loop").run()
            harness.setFocusResult(false)
            await command(harness, "oc-fleet.loop").run()
            harness.engine.on("loop", () => ({ paused: false }))
            await command(harness, "oc-fleet.loop").run()
            harness.engine.on("loop", () => fullLoop)
            harness.setFocusResult(true)
            expect(harness.focusCalls).toContain("s-loop")
            expect(harness.navigations).toContainEqual({ type: "session", sessionID: "s-loop" })

            harness.setInboxCancel(async () => {
                throw new Error("inbox unavailable")
            })
            await command(harness, "oc-fleet.pause").run()
            harness.setInboxCancel(async () => ({}))
            expect(errors).toHaveBeenCalled()
            await command(harness, "oc-fleet.resume").run()

            harness.dialogs.queue.selects.push(undefined)
            await command(harness, "oc-fleet.rules").run()
            harness.dialogs.queue.selects.push(undefined)
            await command(harness, "oc-fleet.maintenance").run()
            harness.dialogs.queue.selects.push(undefined)
            await command(harness, "oc-fleet.sync").run()

            harness.dialogs.queue.prompts.push("Rule title", "Rule text", "", "")
            harness.dialogs.queue.selects.push("must", "requirement")
            await command(harness, "oc-fleet.remember").run()
            expect(harness.engine.calls.some((call) => call.method === "rule_add")).toBe(true)

            harness.dialogs.queue.selects.push("T-0300", undefined)
            await command(harness, "oc-fleet.task").run()

            await command(harness, "oc-fleet.init").run()

            expect(command(harness, "oc-fleet.help").enabled?.()).toBe(true)
            harness.dialogs.gate()
            const pendingHelp = command(harness, "oc-fleet.help").run()
            await settle()
            expect(command(harness, "oc-fleet.help").enabled?.()).toBe(false)
            harness.dialogs.release()
            await pendingHelp
            await settle()
            expect(command(harness, "oc-fleet.help").enabled?.()).toBe(true)

            await command(harness, "oc-fleet.open").run("nonsense")
            await command(harness, "oc-fleet.open").run("sync")
            await command(harness, "oc-fleet.open").run("context")
            await settle()
            expect(harness.toasts.some((toast) => toast.message.includes("Unknown fleet command: nonsense"))).toBe(true)
            expect(harness.engine.calls.some((call) => call.method === "ensure")).toBe(true)
            expect(
                harness.dialogs.calls.some((call) => call.kind === "alert" && call.options.title === "Fleet: TUI help"),
            ).toBe(true)
        } finally {
            errors.mockRestore()
        }
    })

    it("recovers from resume failures and an empty task board", async () => {
        const harness = createHarness()
        harness.engine.on("list", () => [])
        harness.engine.on("status", () => makeStatus())
        harness.engine.on("resume", () => {
            throw new Error("resume failed")
        })
        await plugin.setup(harness.context)
        await command(harness, "oc-fleet.resume").run()
        await command(harness, "oc-fleet.task").run()
        expect(harness.toasts.map((toast) => toast.message)).toContain("resume failed")
        expect(harness.toasts.map((toast) => toast.message)).toContain("The board has no tasks.")
    })
})

describe("TUI board column sorting (collaboration and state-based render tests)", () => {
    const sortableTasks = [
        makeTask({ id: "T-1003", title: "Gamma", status: "ready", priority: 20, updated_at: "2026-01-01T00:00:00Z" }),
        makeTask({ id: "T-1001", title: "Alpha", status: "ready", priority: 30, updated_at: "2026-01-02T00:00:00Z" }),
        makeTask({ id: "T-1002", title: "Beta", status: "ready", priority: 10, updated_at: "2026-01-03T00:00:00Z" }),
    ]

    const multiColumnTasks = [
        makeTask({
            id: "T-3101",
            title: "backlog one",
            status: "backlog",
            priority: 20,
            updated_at: "2026-01-01T00:00:00Z",
        }),
        makeTask({
            id: "T-3102",
            title: "backlog two",
            status: "backlog",
            priority: 10,
            updated_at: "2026-01-03T00:00:00Z",
        }),
        makeTask({
            id: "T-3103",
            title: "backlog three",
            status: "backlog",
            priority: 30,
            updated_at: "2026-01-02T00:00:00Z",
        }),
        makeTask({
            id: "T-3001",
            title: "ready one",
            status: "ready",
            priority: 20,
            updated_at: "2026-01-01T00:00:00Z",
        }),
        makeTask({
            id: "T-3002",
            title: "ready two",
            status: "ready",
            priority: 10,
            updated_at: "2026-01-03T00:00:00Z",
        }),
        makeTask({
            id: "T-3003",
            title: "ready three",
            status: "ready",
            priority: 30,
            updated_at: "2026-01-02T00:00:00Z",
        }),
    ]

    const completedTasks = [
        makeTask({ id: "T-4001", title: "done one", status: "done", completed_at: "2026-01-01T00:00:00Z" }),
        makeTask({ id: "T-4002", title: "done two", status: "done", completed_at: "2026-01-03T00:00:00Z" }),
        makeTask({ id: "T-4003", title: "done three", status: "done", completed_at: "2026-01-02T00:00:00Z" }),
    ]

    // Every key yields a distinct ascending order, so each column sort is proven
    // against the real list timestamps rather than the id tie-break.
    const keyedTasks = [
        makeTask({
            id: "T-2001",
            title: "Alpha",
            status: "ready",
            priority: 20,
            size: "M",
            created_at: "2026-01-04T00:00:00Z",
            updated_at: "2026-01-02T00:00:00Z",
            completed_at: "2026-01-03T00:00:00Z",
            started_at: "2026-01-01T00:00:00Z",
        }),
        makeTask({
            id: "T-2002",
            title: "Bravo",
            status: "ready",
            priority: 10,
            size: "L",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-04T00:00:00Z",
            completed_at: "2026-01-02T00:00:00Z",
            started_at: "2026-01-03T00:00:00Z",
        }),
        makeTask({
            id: "T-2003",
            title: "Charlie",
            status: "ready",
            priority: 30,
            size: "XS",
            created_at: "2026-01-03T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
            completed_at: "2026-01-04T00:00:00Z",
            started_at: "2026-01-02T00:00:00Z",
        }),
        makeTask({
            id: "T-2004",
            title: "Delta",
            status: "ready",
            priority: 40,
            size: "S",
            created_at: "2026-01-02T00:00:00Z",
            updated_at: "2026-01-03T00:00:00Z",
            completed_at: "2026-01-01T00:00:00Z",
            started_at: "2026-01-04T00:00:00Z",
        }),
    ]

    const keyOrders: Array<{ key: SortKey; expected: string[] }> = [
        { key: "priority", expected: ["T-2002", "T-2001", "T-2003", "T-2004"] },
        { key: "created", expected: ["T-2002", "T-2004", "T-2003", "T-2001"] },
        { key: "updated", expected: ["T-2003", "T-2001", "T-2004", "T-2002"] },
        { key: "completed", expected: ["T-2004", "T-2002", "T-2001", "T-2003"] },
        { key: "started", expected: ["T-2001", "T-2003", "T-2002", "T-2004"] },
        { key: "title", expected: ["T-2001", "T-2002", "T-2003", "T-2004"] },
        { key: "size", expected: ["T-2003", "T-2004", "T-2001", "T-2002"] },
    ]

    function expectOrder(container: ParentNode, ids: string[]) {
        const body = text(container)
        const positions = ids.map((id) => body.indexOf(`${id}  `))
        expect(positions.every((position) => position >= 0)).toBe(true)
        expect([...positions].sort((left, right) => left - right)).toEqual(positions)
    }

    function columnsWith(sort: ColumnSort): Record<string, ColumnSort> {
        return Object.fromEntries(
            ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"].map((column) => [
                column,
                { ...sort },
            ]),
        )
    }

    function sortStateWith(overrides: Partial<SortState> = {}): SortState {
        return { ...defaultSortState(), ...overrides }
    }

    function persistedReadySort(key: SortKey): SortState {
        const sort: ColumnSort = { key, direction: "asc" }
        return sortStateWith({
            sync: false,
            active: sort,
            columns: { ...columnsWith({ key: "updated", direction: "desc" }), ready: sort },
        })
    }

    function textCount(container: ParentNode, value: string): number {
        return [...container.querySelectorAll("text")].filter((node) => node.textContent === value).length
    }

    function selectOptions(call: DialogCall | undefined): string[] {
        const options = call?.options.options as Array<{ value: string }> | undefined
        return (options ?? []).map((option) => option.value)
    }

    it("applies the latest-change-first default sort with compact controls on load", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: sortableTasks })

        // Act
        const mounted = await mount(harness)
        try {
            // Assert
            expect(textCount(mounted.container, "Last changed")).toBe(8)
            expect(textCount(mounted.container, "Desc ↓")).toBe(8)
            expect(textCount(mounted.container, "Sort")).toBe(0)
            expect(text(mounted.container)).toContain("[ Link sorts: on ]")
            expectOrder(mounted.container, ["T-1002", "T-1001", "T-1003"])
            expect(mounted.harness.dialogs.calls).toHaveLength(0)
        } finally {
            mounted.dispose()
        }
    })

    it("does not open the sort dialog on mouse press alone", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)
        try {
            // Act
            pressNthExact(mounted.container, "Last changed", 1)
            await settle()

            // Assert
            expect(mounted.harness.dialogs.calls).toHaveLength(0)
            expect(layer(harness, 50).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the sort dialog open after a full mouse press and release", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("priority")
        harness.dialogs.gate()
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Last changed", 1)
            await settle()

            // Assert
            expect(mounted.harness.dialogs.calls).toHaveLength(1)
            const call = mounted.harness.dialogs.calls[0]
            expect(call?.kind).toBe("select")
            expect(call?.options.title).toBe("Sort Ready")
            expect(layer(harness, 50).enabled?.()).toBe(false)
        } finally {
            harness.dialogs.release()
            await settle()
            mounted.dispose()
        }
    })

    it("opens one column-filtered dialog and syncs every column with the key default direction", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)
        try {
            const callsBefore = harness.engine.calls.length

            // Act
            clickNthExact(mounted.container, "Last changed", 1)
            await settle()

            // Assert
            expect(harness.engine.calls).toHaveLength(callsBefore)
            expect(mounted.harness.dialogs.calls).toHaveLength(1)
            const call = mounted.harness.dialogs.calls[0]
            expect(call?.options.title).toBe("Sort Ready")
            expect(selectOptions(call)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "title",
                "size",
                "topological",
            ])
            expect(textCount(mounted.container, "Priority")).toBe(8)
            expect(textCount(mounted.container, "Desc ↓")).toBe(8)
            expectOrder(mounted.container, ["T-3003", "T-3001", "T-3002"])
            expect(mounted.harness.sort.sync).toBe(true)
            expect(mounted.harness.sort.active).toEqual({ key: "priority", direction: "desc" })
            expect(mounted.harness.sort.columns).toEqual(columnsWith({ key: "priority", direction: "desc" }))
        } finally {
            mounted.dispose()
        }
    })

    it("offers backlog only applicable sort choices and restores board shortcuts when dismissed", async () => {
        // Arrange
        // The host dialog resolves select with undefined for both Escape and outside clicks.
        const harness = createHarness()
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push(undefined)
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Last changed", 0)
            await settle()

            // Assert
            expect(mounted.harness.dialogs.calls).toHaveLength(1)
            const call = mounted.harness.dialogs.calls[0]
            expect(call?.options.title).toBe("Sort Backlog")
            expect(selectOptions(call)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "title",
                "size",
                "topological",
            ])
            expectOrder(mounted.container, ["T-3102", "T-3103", "T-3101"])
            expect(mounted.harness.sort).toEqual({})
            expect(layer(harness, 50).enabled?.()).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("offers completed time for done and applies its descending default direction", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { tasks: completedTasks })
        harness.dialogs.queue.selects.push("completed")
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Last changed", 5)
            await settle()

            // Assert
            const call = mounted.harness.dialogs.calls[0]
            expect(selectOptions(call)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "completed",
                "started",
                "title",
                "size",
                "topological",
            ])
            expect(textCount(mounted.container, "Completed")).toBe(8)
            expect(textCount(mounted.container, "Desc ↓")).toBe(8)
            expectOrder(mounted.container, ["T-4002", "T-4003", "T-4001"])
        } finally {
            mounted.dispose()
        }
    })

    it("loads a persisted sort state", async () => {
        // Arrange
        const harness = createHarness({
            sort: sortStateWith({
                sync: false,
                active: { key: "priority", direction: "asc" },
                columns: {
                    ...columnsWith({ key: "updated", direction: "desc" }),
                    ready: { key: "priority", direction: "asc" },
                },
            }),
        })
        wireFullBoard(harness, { tasks: multiColumnTasks })

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            expectOrder(mounted.container, ["T-3002", "T-3001", "T-3003"])
            expect(textCount(mounted.container, "Priority")).toBe(1)
            expect(textCount(mounted.container, "Asc ↑")).toBe(1)
            expect(text(mounted.container)).toContain("[ Link sorts: off ]")
        } finally {
            mounted.dispose()
        }
    })

    it.each(keyOrders)("sorts the ready column by the $key key", async ({ key, expected }) => {
        // Arrange
        const harness = createHarness({ sort: persistedReadySort(key) })
        wireFullBoard(harness, { tasks: keyedTasks })

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            expectOrder(mounted.container, expected)
        } finally {
            mounted.dispose()
        }
    })

    it("focuses a sorted lane on its visually first card", async () => {
        // Arrange
        const backlog = makeTask({ id: "T-1000", title: "Backlog", status: "backlog", priority: 1 })
        const harness = createHarness({ sort: persistedReadySort("priority") })
        wireFullBoard(harness, { tasks: [backlog, ...sortableTasks] })
        const mounted = await mount(harness)
        try {
            pressExact(mounted.container, "Ready")
            await settle()

            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toEqual(["T-1002"])
        } finally {
            mounted.dispose()
        }
    })

    it("navigates the displayed sorted order with the keyboard", async () => {
        // Arrange
        const harness = createHarness({ sort: persistedReadySort("priority") })
        wireFullBoard(harness, { tasks: sortableTasks })
        const mounted = await mount(harness)
        try {
            pressExact(mounted.container, "Ready")
            await settle()

            // Act
            await command(harness, "oc-fleet.board.down").run()
            await settle()

            // Assert
            await command(harness, "oc-fleet.board.open").run()
            await settle()
            expect(
                harness.engine.calls.filter((call) => call.method === "show").map((call) => call.params?.id),
            ).toEqual(["T-1003"])
        } finally {
            mounted.dispose()
        }
    })

    it("flips every column direction with the arrow while synced", async () => {
        // Arrange
        const harness = createHarness({ sort: sortStateWith() })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        const mounted = await mount(harness)
        try {
            // Act
            pressExact(mounted.container, "Desc ↓")
            await settle()

            // Assert
            expect(textCount(mounted.container, "Asc ↑")).toBe(8)
            expectOrder(mounted.container, ["T-3001", "T-3003", "T-3002"])
            expect(mounted.harness.sort.sync).toBe(true)
            expect(mounted.harness.sort.active).toEqual({ key: "updated", direction: "asc" })
            expect(mounted.harness.sort.columns).toEqual(columnsWith({ key: "updated", direction: "asc" }))
        } finally {
            mounted.dispose()
        }
    })

    it("turns sort sync off with the compact sync toggle", async () => {
        // Arrange
        const harness = createHarness({ sort: sortStateWith() })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        const mounted = await mount(harness)
        try {
            // Act
            pressExact(mounted.container, "[ Link sorts: on ]")
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("[ Link sorts: off ]")
            expectOrder(mounted.container, ["T-3002", "T-3003", "T-3001"])
            expect(mounted.harness.sort.sync).toBe(false)
            expect(mounted.harness.sort.active).toEqual({ key: "updated", direction: "desc" })
            expect(mounted.harness.sort.columns).toEqual(columnsWith({ key: "updated", direction: "desc" }))
        } finally {
            mounted.dispose()
        }
    })

    it("preserves independent per-column sorts when sync is off", async () => {
        // Arrange
        const harness = createHarness({
            sort: sortStateWith({
                sync: false,
                columns: columnsWith({ key: "updated", direction: "desc" }),
            }),
        })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Last changed", 1)
            await settle()

            // Assert
            expectOrder(mounted.container, ["T-3003", "T-3001", "T-3002"])
            expect(mounted.harness.sort.sync).toBe(false)
            expect(mounted.harness.sort.active).toEqual({ key: "priority", direction: "desc" })
            expect(mounted.harness.sort.columns).toEqual({
                ...columnsWith({ key: "updated", direction: "desc" }),
                ready: { key: "priority", direction: "desc" },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("re-enables sync and applies the active sort to every column", async () => {
        // Arrange
        const harness = createHarness({
            sort: sortStateWith({
                sync: false,
                active: { key: "priority", direction: "asc" },
                columns: {
                    ...columnsWith({ key: "updated", direction: "desc" }),
                    ready: { key: "priority", direction: "asc" },
                },
            }),
        })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        const mounted = await mount(harness)
        try {
            // Act
            pressExact(mounted.container, "[ Link sorts: off ]")
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("[ Link sorts: on ]")
            expectOrder(mounted.container, ["T-3102", "T-3101", "T-3103"])
            expect(mounted.harness.sort.sync).toBe(true)
            expect(mounted.harness.sort.columns).toEqual(columnsWith({ key: "priority", direction: "asc" }))
        } finally {
            mounted.dispose()
        }
    })

    it("opens the sort dialog from the unsorted engine-order state", async () => {
        // Arrange
        const harness = createHarness({ sort: sortStateWith({ active: undefined, columns: {} }) })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Sort", 1)
            await settle()

            // Assert
            expect(mounted.harness.dialogs.calls[0]?.options).toMatchObject({
                title: "Sort Ready",
                current: "default",
            })
            expectOrder(mounted.container, ["T-3003", "T-3001", "T-3002"])
            expect(textCount(mounted.container, "Priority")).toBe(8)
            expect(textCount(mounted.container, "Desc ↓")).toBe(8)
        } finally {
            mounted.dispose()
        }
    })

    it("clears every column back to engine order with the default choice", async () => {
        // Arrange
        const harness = createHarness({
            sort: sortStateWith({
                active: { key: "priority", direction: "asc" },
                columns: columnsWith({ key: "priority", direction: "asc" }),
            }),
        })
        wireFullBoard(harness, { tasks: multiColumnTasks })
        harness.dialogs.queue.selects.push("default")
        const mounted = await mount(harness)
        try {
            // Act
            clickNthExact(mounted.container, "Priority", 1)
            await settle()

            // Assert
            expectOrder(mounted.container, ["T-3001", "T-3002", "T-3003"])
            expect(textCount(mounted.container, "Sort")).toBe(8)
            expect(textCount(mounted.container, "Asc ↑")).toBe(0)
            expect(textCount(mounted.container, "Desc ↓")).toBe(0)
            expect(mounted.harness.sort.active).toBeUndefined()
            expect(mounted.harness.sort.columns).toEqual({})
        } finally {
            mounted.dispose()
        }
    })

    const topologicalCycleWarning = "Dependency cycle detected; order within the cycle uses priority"

    function topologicalSortState(): SortState {
        const sort: ColumnSort = { key: "topological", direction: "asc" }
        return { sync: true, active: sort, columns: columnsWith(sort) }
    }

    it("orders ready tasks after prerequisites from the full snapshot including archived lanes", async () => {
        // Arrange
        const tasks = [
            makeTask({
                id: "T-5101",
                title: "Archived prerequisite",
                status: "done",
                priority: 1,
                archived_at: "2026-01-04T00:00:00Z",
                deps: [],
            }),
            makeTask({
                id: "T-5102",
                title: "Zeta dependent",
                status: "ready",
                priority: 100,
                deps: ["T-5101"],
            }),
            makeTask({ id: "T-5103", title: "Beta unrelated", status: "ready", priority: 50, deps: [] }),
        ]
        const harness = createHarness()
        wireFullBoard(harness, { tasks })
        harness.dialogs.queue.selects.push("topological")
        const mounted = await mount(harness)
        const callsBefore = harness.engine.calls.length
        try {
            // Act
            clickNthExact(mounted.container, "Last changed", 1)
            await settle()

            // Assert
            const ready = laneText(mounted.container, "Ready")
            expect(ready.indexOf("T-5103")).toBeGreaterThanOrEqual(0)
            expect(ready.indexOf("T-5103")).toBeLessThan(ready.indexOf("T-5102"))
            expect(laneText(mounted.container, "Archived")).toContain("T-5101")
            expect(harness.sort.active).toEqual({ key: "topological", direction: "asc" })
            expect(harness.engine.calls).toHaveLength(callsBefore)
            expect(textCount(mounted.container, "Asc ↑")).toBe(0)
            expect(textCount(mounted.container, "Desc ↓")).toBe(0)
        } finally {
            mounted.dispose()
        }
    })

    it("orders a lane from the full snapshot when no precomputed topology rank is passed", () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-6201", title: "Prerequisite", status: "ready", priority: 1 }),
            makeTask({
                id: "T-6202",
                title: "Dependent",
                status: "ready",
                priority: 100,
                deps: ["T-6201"],
            }),
        ]

        // Act
        const ordered = laneTasksFor(tasks, "ready", "", topologicalSortState().columns)

        // Assert
        expect(ordered.map((task) => task.id)).toEqual(["T-6201", "T-6202"])
    })

    it("switches from topological back to a standard sort with zero engine calls", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-6101", title: "Prerequisite", status: "ready", priority: 10 }),
            makeTask({
                id: "T-6102",
                title: "Dependent",
                status: "ready",
                priority: 100,
                deps: ["T-6101"],
            }),
        ]
        const harness = createHarness({ sort: topologicalSortState() })
        wireFullBoard(harness, { tasks })
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)
        const callsBefore = harness.engine.calls.length
        try {
            // Act
            clickNthExact(mounted.container, "Topological sort", 1)
            await settle()

            // Assert
            expect(mounted.harness.sort.active).toEqual({ key: "priority", direction: "desc" })
            expectOrder(mounted.container, ["T-6102", "T-6101"])
            expect(textCount(mounted.container, "Priority")).toBe(8)
            expect(textCount(mounted.container, "Desc ↓")).toBe(8)
            expect(harness.engine.calls).toHaveLength(callsBefore)
        } finally {
            mounted.dispose()
        }
    })

    it("ignores the direction shortcut when topological sort is active", async () => {
        // Arrange
        const initial = topologicalSortState()
        const harness = createHarness({ sort: initial })
        wireFullBoard(harness, { tasks: sortableTasks })
        const mounted = await mount(harness)
        const callsBefore = harness.engine.calls.length
        try {
            // Act
            await command(harness, "oc-fleet.board.direction").run()
            await settle()

            // Assert
            expect(harness.sort.active).toEqual(initial.active)
            expect(harness.sort.columns).toEqual(initial.columns)
            expect(harness.engine.calls).toHaveLength(callsBefore)
            expect(textCount(mounted.container, "Asc ↑")).toBe(0)
            expect(textCount(mounted.container, "Desc ↓")).toBe(0)
        } finally {
            mounted.dispose()
        }
    })

    it("shows the cycle warning line while topological sort is active", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-5201", status: "ready", priority: 2, deps: ["T-5202"] }),
            makeTask({ id: "T-5202", status: "ready", priority: 1, deps: ["T-5201"] }),
        ]
        const harness = createHarness({ sort: topologicalSortState() })
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        try {
            // Act
            const rendered = text(mounted.container)

            // Assert
            expect(rendered).toContain(topologicalCycleWarning)
        } finally {
            mounted.dispose()
        }
    })

    it("omits the cycle warning line for non-topological sorts", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-5301", status: "ready", priority: 2, deps: ["T-5302"] }),
            makeTask({ id: "T-5302", status: "ready", priority: 1, deps: ["T-5301"] }),
        ]
        const harness = createHarness()
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        try {
            // Act
            const rendered = text(mounted.container)

            // Assert
            expect(rendered).not.toContain(topologicalCycleWarning)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the sort cycle warning alongside a board read error", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-5401", status: "ready", priority: 2, deps: ["T-5402"] }),
            makeTask({ id: "T-5402", status: "ready", priority: 1, deps: ["T-5401"] }),
        ]
        const harness = createHarness({ sort: topologicalSortState() })
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        harness.engine.on("list", () => {
            throw new Error("engine exploded")
        })
        try {
            // Act
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()

            // Assert
            const rendered = text(mounted.container)
            expect(rendered).toContain(topologicalCycleWarning)
            expect(rendered).toContain("engine exploded")
            expect(rendered).toContain("[ retry ]")
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI board panel width fitting (state-based render tests)", () => {
    it("fits long pause and blocked-reason text into a narrow panel", async () => {
        // Arrange
        const harness = createHarness({ width: 40, height: 40 })
        wireLongPanelLines(harness)

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const lines = textLines(mounted.container)
            expect(lines.every((line) => !line.includes("\n"))).toBe(true)
            expect(lines.every((line) => displayWidth(line) <= 38)).toBe(true)
            const paused = lines.find((line) => line.startsWith("PAUSED · "))
            expect(paused).toHaveLength(38)
            expect(paused?.startsWith("PAUSED · Idle tick churn")).toBe(true)
            expect(paused?.endsWith("…")).toBe(true)
            const blocked = lines.find((line) => line.includes("Parked for touch"))
            expect(blocked).toHaveLength(38)
            expect(blocked?.endsWith("…")).toBe(true)
            expect(text(mounted.container)).not.toContain("resume after the merge lands")
        } finally {
            mounted.dispose()
        }
    })

    it("fits long pause text into a standard-width panel", async () => {
        // Arrange
        const harness = createHarness({ width: 100, height: 40 })
        wireLongPanelLines(harness)

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const lines = textLines(mounted.container)
            expect(lines.every((line) => !line.includes("\n"))).toBe(true)
            expect(lines.every((line) => displayWidth(line) <= 98)).toBe(true)
            const paused = lines.find((line) => line.startsWith("PAUSED · "))
            expect(paused).toHaveLength(98)
            expect(paused?.endsWith("…")).toBe(true)
            const tick = lines.find((line) => line.startsWith("needs tick: suppressed"))
            expect(tick).toHaveLength(98)
            const loop = lines.find((line) => line.startsWith("loop paused"))
            expect(loop).toHaveLength(98)
            expect(text(mounted.container)).not.toContain("resume after the merge lands")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps a long pause reason intact on one line in a wide panel", async () => {
        // Arrange
        const harness = createHarness({ width: 160, height: 40 })
        wireLongPanelLines(harness)

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const lines = textLines(mounted.container)
            expect(lines.every((line) => !line.includes("\n"))).toBe(true)
            expect(lines.every((line) => displayWidth(line) <= 158)).toBe(true)
            const flattened = longPauseReason.replace(/\s+/g, " ").trim()
            const paused = lines.find((line) => line.startsWith("PAUSED · "))
            expect(paused).toBe(`PAUSED · ${flattened}  /repo`)
            const blocked = lines.find((line) => line.includes("Parked for touch overlap"))
            expect(blocked).toBe(`  ████████ 3  ${longBlockedReason.slice(0, 79)}…`)
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI board panel display-width hardening (state-based render tests)", () => {
    const longEngineError = "maintenance notice: 日本語のワークスペースが長い説明文で表示されています。".repeat(4)
    const wideRoot = "/workspaces/日本語のとても長いプロジェクト/🚀-project"
    const wideBlockedReason = "待機中: 二つの競合するエージェントが同じファイルを同時に変更しています 🚀"

    const panelWidths = [
        { label: "narrow", width: 40, content: 38, truncated: true },
        { label: "standard", width: 100, content: 98, truncated: false },
        { label: "wide", width: 160, content: 158, truncated: false },
    ]

    for (const { label, width, content, truncated } of panelWidths) {
        it(`fits a non-ASCII path and blocked reason into a ${label} panel`, async () => {
            // Arrange
            const harness = createHarness({ width, height: 40 })
            wireFullBoard(harness, {
                status: makeStatus({
                    paused: true,
                    needs_tick: true,
                    reasons: [],
                    paused_reason: "待機",
                    root: wideRoot,
                }),
            })
            harness.engine.on("stats", () => ({ ...fullStats, blocked_reasons: { [wideBlockedReason]: 3 } }))

            // Act
            const mounted = await mount(harness)

            // Assert
            try {
                const lines = textLines(mounted.container)
                const header = lines.find((line) => line.includes("/workspaces/日本語"))
                const blocked = lines.find((line) => line.includes("待機中"))
                expect(header).toBeDefined()
                expect(blocked).toBeDefined()
                expect(lines.every((line) => !line.includes("\n"))).toBe(true)
                expect(lines.every((line) => displayWidth(line) <= content)).toBe(true)
                expect(hasLoneSurrogate(header!)).toBe(false)
                expect(hasLoneSurrogate(blocked!)).toBe(false)
                if (truncated) {
                    expect(header!.endsWith("…")).toBe(true)
                    expect(blocked!.endsWith("…")).toBe(true)
                    expect(text(mounted.container)).not.toContain(wideRoot)
                    expect(text(mounted.container)).not.toContain(wideBlockedReason)
                } else {
                    expect(header!.endsWith(wideRoot)).toBe(true)
                    expect(blocked!.endsWith(wideBlockedReason)).toBe(true)
                }
            } finally {
                mounted.dispose()
            }
        })

        it(`fits a long non-ASCII error beside the retry action in a ${label} panel`, async () => {
            // Arrange
            const harness = createHarness({ width, height: 40 })
            harness.engine.on("list", () => {
                throw new Error(longEngineError)
            })
            harness.engine.on("status", () => {
                throw new Error(longEngineError)
            })
            harness.engine.on("loop", () => {
                throw new Error(longEngineError)
            })

            // Act
            const mounted = await mount(harness)

            // Assert
            try {
                const lines = [...mounted.container.querySelectorAll("text")].map((node) => node.textContent ?? "")
                const errorLine = lines.find((line) => line.startsWith("maintenance notice"))
                const retry = lines.find((line) => line === "[ retry ]")
                expect(errorLine).toBeDefined()
                expect(retry).toBeDefined()
                expect(hasLoneSurrogate(errorLine!)).toBe(false)
                expect(displayWidth(errorLine!)).toBeLessThanOrEqual(content - displayWidth("[ retry ]") - 1)
                expect(displayWidth(errorLine!) + 1 + displayWidth(retry!)).toBeLessThanOrEqual(content)
                expect(errorLine!.endsWith("…")).toBe(true)
            } finally {
                mounted.dispose()
            }
        })
    }

    it("renders the maintenance guidance footer in a narrow panel", async () => {
        // Arrange
        const harness = createHarness({ width: 40, height: 40 })
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const footer = textLines(mounted.container).find((line) => line === "/fleet maintenance · /fleet sync")
            expect(footer).toBeDefined()
            expect(displayWidth(footer!)).toBeLessThanOrEqual(38)
        } finally {
            mounted.dispose()
        }
    })

    it("detects a lone high surrogate at the end of a line", () => {
        // Arrange
        const value = "ok\uD83D"

        // Act
        const lone = hasLoneSurrogate(value)

        // Assert
        expect(lone).toBe(true)
    })

    it("keeps the /fleet init guidance actionable in a 40-column panel", async () => {
        // Arrange
        const harness = createHarness({ width: 40, height: 40, withLocation: false })
        harness.engine.on("list", () => {
            throw new Error("fleet is not initialized")
        })
        harness.engine.on("status", () => makeStatus())
        harness.engine.on("loop", () => fullLoop)

        // Act
        const mounted = await mount(harness)

        // Assert
        try {
            const guidance = textLines(mounted.container).find((line) => line.startsWith("Run /fleet init"))
            expect(guidance).toBe("Run /fleet init to create a board.")
            expect(displayWidth(guidance!)).toBeLessThanOrEqual(38)
        } finally {
            mounted.dispose()
        }
    })

    async function mountDetailFixture() {
        const attachment: AttachmentMetadata = {
            id: "a-1",
            task_id: "T-0200",
            original_file_name: "レポート.png",
            display_name: "レポート.png",
            media_type: "image/png",
            byte_size: 2048,
            sha256: "abc",
            created_at: "2026-01-01T00:00:00Z",
            storage_path: "/very/long/日本語/ストレージ/🚀/レポート.png",
        }
        const detailTask = {
            ...makeTask({
                id: "T-0200",
                title: "日本語のとても長いタイトルを持つタスクの詳細ビュー",
                status: "blocked",
                blocked_reason:
                    "待機中: 二つの競合するエージェントが同じファイルを同時に変更しています\n🚀 二番目の行もとても長いので切り詰められます",
            }),
            attachments: [attachment],
            attachment_count: 1,
        }
        const harness = createHarness({ width: 40, height: 40 })
        wireFullBoard(harness, { tasks: [detailTask] })
        const mounted = await mount(harness)
        return { harness, mounted }
    }

    it("fits the detail header inside the scrollbar gutter", async () => {
        // Arrange
        const { harness, mounted } = await mountDetailFixture()

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            const lines = textLines(mounted.container)
            const start = lines.findIndex((line) => line.startsWith("T-0200 ·"))
            const status = lines.findIndex((line, index) => index > start && line.includes("blocked · review"))
            const headerLines = lines.slice(start, status)
            expect(start).toBeGreaterThanOrEqual(0)
            expect(headerLines.length).toBeGreaterThan(1)
            for (const line of headerLines) expect(displayWidth(line)).toBeLessThanOrEqual(37)
            expect(headerLines.slice(1).join("")).toBe("日本語のとても長いタイトルを持つタスクの詳細ビュー")
        } finally {
            mounted.dispose()
        }
    })

    it("fits the attachment storage path inside the scrollbar gutter", async () => {
        // Arrange
        const { harness, mounted } = await mountDetailFixture()

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            const storage = textLines(mounted.container).find((line) => line.includes("ストレージ"))
            expect(storage).toBeDefined()
            expect(storage!.endsWith("…")).toBe(true)
            expect(displayWidth(storage!)).toBeLessThanOrEqual(37)
        } finally {
            mounted.dispose()
        }
    })

    it("fits the detail footer to the panel content width", async () => {
        // Arrange
        const { harness, mounted } = await mountDetailFixture()

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            const footer = textLines(mounted.container).find((line) => line.startsWith("esc / backspace"))
            expect(footer).toBeDefined()
            expect(footer!.endsWith("…")).toBe(true)
            expect(displayWidth(footer!)).toBeLessThanOrEqual(38)
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the blocked reason multi-line and bounds each row to the gutter", async () => {
        // Arrange
        const { harness, mounted } = await mountDetailFixture()

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            const blocked = textLines(mounted.container).find((line) => line.includes("待機中"))
            expect(blocked).toBeDefined()
            const blockedRows = blocked!.split("\n")
            expect(blockedRows).toHaveLength(2)
            for (const row of blockedRows) {
                expect(row.endsWith("…")).toBe(true)
                expect(displayWidth(row)).toBeLessThanOrEqual(37)
            }
        } finally {
            mounted.dispose()
        }
    })

    it("renders the detail view without lone surrogates", async () => {
        // Arrange
        const { harness, mounted } = await mountDetailFixture()

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            const lines = textLines(mounted.container)
            expect(lines.every((line) => !hasLoneSurrogate(line))).toBe(true)
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI keyboard board controls (collaboration tests)", () => {
    it("starts a tick from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: true, session: "s-tick" }))
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.tick").run()
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "tick")).toBe(true)
            expect(harness.toasts.map((toast) => toast.message)).toContain("tick started")
        } finally {
            mounted.dispose()
        }
    })

    it("pauses auto-ticks from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("pause", () => ({ paused: true }))
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.pause").run()
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "pause")).toBe(true)
            expect(harness.toasts.map((toast) => toast.message)).toContain("Fleet auto-ticks paused.")
        } finally {
            mounted.dispose()
        }
    })

    it("resumes auto-ticks from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness, { status: makeStatus({ paused: true }) })
        harness.engine.on("resume", () => ({}))
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.pause").run()
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "resume")).toBe(true)
            expect(harness.toasts.map((toast) => toast.message)).toContain("Fleet auto-ticks resumed.")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the selected lane sort dialog from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.dialogs.queue.selects.push("priority")
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.sort").run()
            await settle()

            // Assert
            expect(harness.dialogs.calls[0]).toMatchObject({ kind: "select", options: { title: "Sort Ready" } })
            expect(harness.sort.active).toEqual({ key: "priority", direction: "desc" })
            expect(harness.sort.columns).toMatchObject({ ready: { key: "priority", direction: "desc" } })
        } finally {
            mounted.dispose()
        }
    })

    it("ignores the sort shortcut on an empty all lane without opening a dialog or persisting a sort key", async () => {
        // Arrange
        const initial: SortState = {
            sync: false,
            active: { key: "updated", direction: "desc" },
            columns: Object.fromEntries(
                ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"].map((column) => [
                    column,
                    { key: "updated" as const, direction: "desc" as const },
                ]),
            ),
        }
        const harness = createHarness({ sort: initial })
        wireFullBoard(harness, { tasks: [] })
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.sort").run()
            await settle()

            // Assert
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(harness.sort.active).toEqual(initial.active)
            expect(harness.sort.columns).toEqual(initial.columns)
        } finally {
            mounted.dispose()
        }
    })

    it("flips the selected lane sort direction from the board keymap", async () => {
        // Arrange
        const sort: SortState = {
            sync: false,
            active: { key: "updated", direction: "desc" },
            columns: Object.fromEntries(
                ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"].map((column) => [
                    column,
                    { key: "updated" as const, direction: "desc" as const },
                ]),
            ),
        }
        const harness = createHarness({ sort })
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.direction").run()
            await settle()

            // Assert
            expect(harness.sort.columns).toMatchObject({
                ready: { key: "updated", direction: "asc" },
                backlog: { key: "updated", direction: "desc" },
            })
            expect(textLines(mounted.container)).toContain("Asc ↑")
        } finally {
            mounted.dispose()
        }
    })

    it("ignores the direction shortcut on an empty all lane without persisting a sort change", async () => {
        // Arrange
        const initial: SortState = {
            sync: false,
            active: { key: "updated", direction: "desc" },
            columns: Object.fromEntries(
                ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"].map((column) => [
                    column,
                    { key: "updated" as const, direction: "desc" as const },
                ]),
            ),
        }
        const harness = createHarness({ sort: initial })
        wireFullBoard(harness, { tasks: [] })
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.direction").run()
            await settle()

            // Assert
            expect(harness.sort.active).toEqual(initial.active)
            expect(harness.sort.columns).toEqual(initial.columns)
        } finally {
            mounted.dispose()
        }
    })

    it("toggles sort sync from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.sync").run()
            await settle()

            // Assert
            expect(harness.sort.sync).toBe(false)
            expect(text(mounted.container)).toContain("[ Link sorts: off ]")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the loop session from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.loop").run()
            await settle()

            // Assert
            expect(harness.focusCalls).toContain("s-loop")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the orchestrator session from the board keymap", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.orchestrator").run()
            await settle()

            // Assert
            expect(harness.focusCalls).toContain("s-parent")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the orchestrator session from the legacy coordinator keymap id", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.coordinator").run()
            await settle()

            // Assert
            expect(harness.focusCalls).toContain("s-parent")
        } finally {
            mounted.dispose()
        }
    })

    it("checks again from the refresh binding when the board is missing", async () => {
        // Arrange
        const harness = createHarness({ withLocation: false, withFeedback: "missing", withBackground: false })
        harness.engine.on("list", () => {
            throw new Error("fleet is not initialized")
        })
        harness.engine.on("status", () => makeStatus())
        harness.engine.on("loop", () => fullLoop)
        const mounted = await mount(harness)
        harness.engine.on("list", () => boardTasks)

        try {
            // Act
            await command(harness, "oc-fleet.board.refresh").run()
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "ensure")).toBe(true)
            expect(text(mounted.container)).toContain("T-0300  Ready work")
            expect(text(mounted.container)).not.toContain("No Fleet board in this workspace")
            expect(harness.toasts.map((toast) => toast.message)).toContain("Board refreshed.")
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI keyboard attachment controls (collaboration tests)", () => {
    const firstAttachment: AttachmentMetadata = {
        id: "A-0200",
        task_id: "T-0200",
        original_file_name: "diagram.png",
        display_name: "diagram.png",
        media_type: "image/png",
        byte_size: 2048,
        sha256: "abc123",
        created_at: "2026-01-03T00:00:00Z",
        storage_path: "attachments/T-0200/A-0200",
    }
    const secondAttachment: AttachmentMetadata = {
        id: "A-0201",
        task_id: "T-0200",
        original_file_name: "notes.txt",
        display_name: "notes.txt",
        media_type: "text/plain",
        byte_size: 12,
        sha256: "def456",
        created_at: "2026-01-03T00:00:00Z",
        storage_path: "attachments/T-0200/A-0201",
    }
    const taskWithAttachments = {
        ...makeTask({ id: "T-0200", title: "Attachment task" }),
        attachments: [firstAttachment, secondAttachment],
        attachment_count: 2,
    }
    const taskWithoutAttachments = makeTask({ id: "T-0201", title: "Plain task" })

    async function mountDetail(tasks: BoardTask[]) {
        const harness = createHarness()
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        await command(harness, "oc-fleet.board.open").run()
        await settle()
        return { harness, mounted }
    }

    it("selects the next attachment and moves the pointer marker", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithAttachments])

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-next").run()
            await settle()

            // Assert
            expect(textLines(mounted.container)).toContain("  ▸ notes.txt · text/plain · 12 B")
            expect(textLines(mounted.container)).toContain("  diagram.png · image/png · 2.0 KiB")
            expect(findByText(mounted.container, "  ▸ notes.txt").getAttribute("fg")).toBe("#00ffff")
            expect(findByText(mounted.container, "  diagram.png · image/png").getAttribute("fg")).toBe("#ffffff")
        } finally {
            mounted.dispose()
        }
    })

    it("wraps to the previous attachment with the previous binding", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithAttachments])

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-prev").run()
            await settle()

            // Assert
            expect(textLines(mounted.container)).toContain("  ▸ notes.txt · text/plain · 12 B")
            expect(textLines(mounted.container)).toContain("  diagram.png · image/png · 2.0 KiB")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the add-attachment prompt from the detail keymap", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithAttachments])
        harness.dialogs.queue.prompts.push(undefined)

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-add").run()
            await settle()

            // Assert
            expect(harness.dialogs.calls[0]).toMatchObject({
                kind: "prompt",
                options: { title: "Attachment path", placeholder: "/path/to/file" },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("removes the selected attachment from the detail keymap", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithAttachments])
        harness.dialogs.queue.confirms.push(true)
        harness.engine.on("remove_attachment", () => ({}))

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-remove").run()
            await settle()

            // Assert
            expect(harness.dialogs.calls[0]).toMatchObject({
                kind: "confirm",
                options: { title: "Remove attachment", message: "Remove diagram.png?" },
            })
            expect(harness.engine.calls.find((call) => call.method === "remove_attachment")?.params).toEqual({
                id: "T-0200",
                attachment_id: "A-0200",
            })
            expect(harness.toasts.map((toast) => toast.message)).toContain("T-0200 attachment removed")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the selected attachment and reports open failures", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithAttachments])
        harness.engine.on("open_attachment", () => {
            throw new Error("open down")
        })

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-open").run()
            await settle()

            // Assert
            expect(harness.engine.calls.find((call) => call.method === "open_attachment")?.params).toEqual({
                id: "T-0200",
                attachment_id: "A-0200",
            })
            expect(harness.toasts.map((toast) => toast.message)).toContain("Attachment open failed: open down")
        } finally {
            mounted.dispose()
        }
    })

    it("leaves attachment cycling inert when the detail has no attachments", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithoutAttachments])

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-next").run()
            await settle()

            // Assert
            expect(text(mounted.container)).toContain("Attachments (0)")
            expect(harness.dialogs.calls).toHaveLength(0)
            expect(harness.toasts).toHaveLength(0)
        } finally {
            mounted.dispose()
        }
    })

    it("leaves attachment open inert when the detail has no attachments", async () => {
        // Arrange
        const { harness, mounted } = await mountDetail([taskWithoutAttachments])

        try {
            // Act
            await command(harness, "oc-fleet.detail.attachment-open").run()
            await settle()

            // Assert
            expect(harness.engine.calls.some((call) => call.method === "open_attachment")).toBe(false)
            expect(harness.dialogs.calls).toHaveLength(0)
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI small-terminal layout and readability (state-based render tests)", () => {
    it("collapses panel diagnostics on very short terminals while keeping board controls and cards", async () => {
        // Arrange
        const harness = createHarness({ width: 150, height: 24 })
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const body = text(mounted.container)
            expect(body).toContain("WIP")
            expect(body).toContain("needs tick: yes — ready work")
            expect(body).not.toContain("distribution")
            expect(body).toContain("T-0300")
            expect(body).toContain("↑↓ task")
        } finally {
            mounted.dispose()
        }
    })

    it("clamps a popup shell to a 10x10 terminal instead of clipping borders", async () => {
        // Arrange
        const harness = createHarness({ viewMode: "popup", width: 10, height: 10 })
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const root = mounted.container.firstElementChild?.firstElementChild
            expect(root?.getAttribute("width")).toBe("10")
            expect(root?.getAttribute("height")).toBe("10")
            expect(root?.getAttribute("border")).toBe("true")
            expect(text(mounted.container)).toContain("[ view: popup ]")
        } finally {
            mounted.dispose()
        }
    })

    it("scrolls the selected card vertically into view", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-5001", title: "First card", status: "ready", updated_at: "2026-01-03T00:00:00Z" }),
            makeTask({ id: "T-5002", title: "Second card", status: "ready", updated_at: "2026-01-02T00:00:00Z" }),
            makeTask({ id: "T-5003", title: "Third card", status: "ready", updated_at: "2026-01-01T00:00:00Z" }),
        ]
        const harness = createHarness()
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        const scroller = mounted.container.querySelector<
            Element & {
                width?: number
                height?: number
                scrollLeft?: number
                scrollTop?: number
                viewport?: { height?: number }
            }
        >("scrollbox")
        if (!scroller) throw new Error("missing board scrollbox")
        scroller.width = undefined
        scroller.height = 8
        scroller.viewport = { height: undefined }
        Object.defineProperty(scroller, "scrollLeft", { value: undefined, writable: true, configurable: true })
        Object.defineProperty(scroller, "scrollTop", { value: undefined, writable: true, configurable: true })

        try {
            // Act
            await command(harness, "oc-fleet.board.down").run()
            await settle()

            // Assert
            expect(scroller.scrollTop).toBe(1)
        } finally {
            mounted.dispose()
        }
    })

    it("derives selected-card visibility from the render viewport height instead of outer box geometry", async () => {
        // Arrange
        const tasks = [
            makeTask({ id: "T-5101", title: "First card", status: "ready", updated_at: "2026-01-03T00:00:00Z" }),
            makeTask({ id: "T-5102", title: "Second card", status: "ready", updated_at: "2026-01-02T00:00:00Z" }),
            makeTask({ id: "T-5103", title: "Third card", status: "ready", updated_at: "2026-01-01T00:00:00Z" }),
        ]
        const harness = createHarness()
        wireFullBoard(harness, { tasks })
        const mounted = await mount(harness)
        const scroller = mounted.container.querySelector<
            Element & {
                width?: number
                height?: number
                scrollLeft?: number
                scrollTop?: number
                viewport?: { height?: number }
            }
        >("scrollbox")
        if (!scroller) throw new Error("missing board scrollbox")
        scroller.width = undefined
        scroller.height = 9
        scroller.viewport = { height: 7 }
        Object.defineProperty(scroller, "scrollLeft", { value: undefined, writable: true, configurable: true })
        Object.defineProperty(scroller, "scrollTop", { value: undefined, writable: true, configurable: true })

        try {
            // Act
            await command(harness, "oc-fleet.board.down").run()
            await settle()

            // Assert
            expect(scroller.scrollTop).toBe(2)
        } finally {
            mounted.dispose()
        }
    })

    it("truncates wide card metadata to the fixed card interior width", async () => {
        // Arrange
        const wide = makeTask({
            id: "T-5200",
            title: "Wide metadata card",
            status: "ready",
            owner: "very-long-owner-name",
        })
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [wide] })

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const metaLine = textLines(mounted.container).find((line) =>
                line.trimStart().startsWith("P10 · S · standard · @"),
            )
            expect(metaLine).toBeDefined()
            expect(displayWidth(metaLine ?? "")).toBeLessThanOrEqual(CARD_CONTENT_WIDTH)
            expect(metaLine).toMatch(/…$/)
        } finally {
            mounted.dispose()
        }
    })

    it("fits long card title, reference, and flag lines to the card interior width", async () => {
        // Arrange
        const long = makeTask({
            id: "T-5300",
            title: "A very long task title that would wrap the fixed card",
            status: "backlog",
            owner: "coordinator-with-a-long-name",
            deps: ["T-0001", "T-0002"],
            sync_reference: "#42-with-a-very-long-sync-reference",
        })
        const harness = createHarness()
        wireFullBoard(harness, { tasks: [long] })

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const lines = textLines(mounted.container)
            const titleLine = lines.find((line) => line.includes("A very long task title"))
            const continuation = lines.find((line) => line.includes("that would wrap"))
            const metaLine = lines.find((line) => line.startsWith("  P10 · S · standard · @"))
            const referenceLine = lines.find((line) => line.startsWith("  #42-"))
            const flagLine = lines.find((line) => line.startsWith("  owner coordinator"))
            const cardLines = [titleLine, continuation, metaLine, referenceLine, flagLine]
            for (const line of cardLines) {
                expect(line).toBeDefined()
                expect(displayWidth(line ?? "")).toBeLessThanOrEqual(CARD_CONTENT_WIDTH)
            }
            for (const line of [continuation, metaLine, referenceLine, flagLine]) expect(line).toMatch(/…$/)
        } finally {
            mounted.dispose()
        }
    })

    it("renders aligned metadata rows with section, status, and muted hierarchy", async () => {
        // Arrange
        const harness = createHarness({ width: 160, height: 40 })
        wireFullBoard(harness, { tasks: [fullTask] })
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            expect(findExactNth(mounted.container, "▌ Metadata", 0).getAttribute("fg")).toBe("#ffffff")
            expect(findExactNth(mounted.container, "▌ Metadata", 0).getAttribute("attributes")).toBe("1")
            expect(findByText(mounted.container, "review · review 1/2").getAttribute("fg")).toBe("#00ffff")
            expect(findExactNth(mounted.container, "▌ Task", 0).getAttribute("fg")).toBe("#888888")
            expect(findExactNth(mounted.container, "▌ Timeline", 0).getAttribute("fg")).toBe("#888888")
            expect(findExactNth(mounted.container, "▌ Code", 0).getAttribute("fg")).toBe("#888888")
            expect(findExactNth(mounted.container, "▌ Tracking", 0).getAttribute("fg")).toBe("#888888")
            expect(findByText(mounted.container, "  priority   P10").getAttribute("fg")).toBe("#ffffff")
            expect(findByText(mounted.container, "  risk       standard").getAttribute("fg")).toBe("#00ffff")
            expect(findByText(mounted.container, "  parent     T-0001 [ open ]").getAttribute("fg")).toBe("#00ffff")
            expect(findByText(mounted.container, "  head       abcdef1234567890").getAttribute("fg")).toBe("#ffffff")
            expect(findByText(mounted.container, "  touches    plugin/src/tui.tsx").getAttribute("fg")).toBe("#ffffff")
            expect(text(mounted.container)).toContain("▌ Attachments (0)")
        } finally {
            mounted.dispose()
        }
    })

    it("renders keyboard hints for every board control in the footer", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)

        // Act
        const mounted = await mount(harness)

        try {
            // Assert
            const lines = textLines(mounted.container)
            expect(lines).toContain("↑↓ task · ←→ lane · enter open · a actions")
            expect(lines).toContain("r refresh/check again · / filter · v view · esc close")
            expect(lines).toContain("t tick · p pause/resume · s sort · d direction · y link sorts")
            expect(lines).toContain("l loop · c orchestrator · click/wheel work")
            expect(lines).toContain("/fleet maintenance · /fleet sync")
        } finally {
            mounted.dispose()
        }
    })

    it("renders keyboard hints for every detail attachment control", async () => {
        // Arrange
        const harness = createHarness({ width: 160, height: 40 })
        wireFullBoard(harness)
        const mounted = await mount(harness)

        try {
            // Act
            await command(harness, "oc-fleet.board.open").run()
            await settle()

            // Assert
            expect(textLines(mounted.container)).toContain(
                "esc / backspace / b back · ↑↓ scroll · a actions · [ ] select attachment · u add · o open · x remove · wheel scroll",
            )
        } finally {
            mounted.dispose()
        }
    })
})

// Collaboration tests for TUI logging producers: UI events go through the
// tui_log RPC path with catalog records and never block or alter UI control flow.
describe("TUI logging producers (collaboration tests)", () => {
    // Test kind: collaboration test between board mount and the tui_log RPC port.
    it("emits a catalog ui view record through tui_log when the board mounts", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: false, reason: "no work" }))
        let mounted: Awaited<ReturnType<typeof mount>> | undefined
        try {
            // Act
            mounted = await mount(harness)
            await settle()

            // Assert
            const records = harness.engine.tuiLogs.flatMap((entry) => entry.input.records)
            expect(harness.engine.tuiLogs[0]?.options).toEqual({ location: { directory: "/sessions/repo" } })
            expect(records).toContainEqual({ event: "ui.view.open", attrs: { view: "board" } })
            expect(harness.engine.calls.some((call) => call.method === "log")).toBe(false)
        } finally {
            mounted?.dispose()
        }
    })

    // Test kind: collaboration test between the tick command and the tui_log RPC port.
    it("emits a catalog ui action record when the tick command runs", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => ({ started: false, reason: "no work" }))
        const mounted = await mount(harness)
        try {
            await settle()
            harness.engine.tuiLogs.length = 0

            // Act
            await command(harness, "oc-fleet.board.tick").run()
            await settle()

            // Assert
            const records = harness.engine.tuiLogs.flatMap((entry) => entry.input.records)
            expect(records).toContainEqual({ event: "ui.action.invoke", attrs: { action: "tick" } })
            expect(harness.engine.calls.some((call) => call.method === "log")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    // Test kind: collaboration test between a failing tick command, the error
    // toast, and the tui_log RPC port.
    it("emits a catalog ui error record when a tick action fails", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("tick", () => {
            throw new Error("tick down")
        })
        const mounted = await mount(harness)
        try {
            await settle()

            // Act
            await command(harness, "oc-fleet.board.tick").run()
            await settle()

            // Assert
            const records = harness.engine.tuiLogs.flatMap((entry) => entry.input.records)
            expect(records).toContainEqual({
                event: "ui.error",
                attrs: { operation: "action", code: "failed" },
            })
            expect(harness.toasts).toContainEqual({ message: "tick down", variant: "error" })
        } finally {
            mounted.dispose()
        }
    })

    // Test kind: collaboration test between a rejected tui_log write, a failing
    // tick command, and the error toast.
    it("keeps the error toast when tick fails and tui_log rejects", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        let rejections = 0
        harness.engine.on("tick", () => {
            throw new Error("tick down")
        })
        harness.engine.tui_log = async () => {
            rejections += 1
            throw new Error("log down")
        }
        const mounted = await mount(harness)
        try {
            await settle()
            rejections = 0

            // Act
            await command(harness, "oc-fleet.board.tick").run()
            await settle()

            // Assert
            expect(rejections).toBeGreaterThan(0)
            expect(harness.toasts).toContainEqual({ message: "tick down", variant: "error" })
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI restart loop action (headless render checks per layout)", () => {
    const layouts: Array<{
        name: string
        options: Parameters<typeof createHarness>[0]
        home: boolean
        detail: boolean
    }> = [
        { name: "side panel", options: { viewMode: "panel" }, home: false, detail: false },
        { name: "popup", options: { viewMode: "popup", width: 100, height: 30 }, home: false, detail: false },
        { name: "task detail", options: { viewMode: "panel" }, home: false, detail: true },
        {
            name: "home route popup",
            options: { viewMode: "popup", withBackground: false },
            home: true,
            detail: false,
        },
    ]

    for (const { name, options, home, detail } of layouts) {
        it(`shows the restart control and reports fixed copy in the ${name} layout`, async () => {
            // Arrange
            const harness = createHarness(options)
            wireFullBoard(harness)
            harness.engine.on("restart_loop", () => ({ ok: true, action: "restarted", session: "s-new" }))
            const mounted = await mount(harness)
            try {
                if (home) harness.setRoute({ type: "home" })
                if (detail) {
                    await command(harness, "oc-fleet.board.open").run()
                    await settle()
                }

                // Act
                press(mounted.container, "[ restart loop ]")
                await settle()

                // Assert
                const call = harness.engine.calls.find((item) => item.method === "restart_loop")
                expect(call?.params).toMatchObject({ expected_session: "s-loop" })
                expect(harness.toasts.map((toast) => toast.message)).toContain("Fleet loop restarted.")
            } finally {
                mounted.dispose()
            }
        })
    }

    it("reports an already replaced loop from the palette command", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("restart_loop", () => ({ ok: true, action: "already_replaced", session: "s-live" }))
        const mounted = await mount(harness)
        try {
            // Act
            await command(harness, "oc-fleet.restartLoop").run()
            await settle()

            // Assert
            expect(harness.toasts.map((toast) => toast.message)).toContain(
                "Fleet loop already replaced. Nothing was changed.",
            )
        } finally {
            mounted.dispose()
        }
    })

    it("restarts from the palette without an expected session or parent when none exist", async () => {
        // Arrange
        const harness = createHarness({ viewMode: "popup", withBackground: false })
        wireFullBoard(harness)
        harness.engine.on("loop", () => undefined)
        harness.engine.on("restart_loop", () => ({ ok: true, action: "restarted", session: "s-new" }))
        harness.setRoute({ type: "home" })
        const mounted = await mount(harness)
        try {
            // Act
            await command(harness, "oc-fleet.restartLoop").run()
            await settle()

            // Assert
            const call = harness.engine.calls.find((item) => item.method === "restart_loop")
            expect(Object.keys(call?.params ?? {})).toEqual(["root"])
        } finally {
            mounted.dispose()
        }
    })

    it("restarts from the board control without an expected session when no loop exists", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("loop", () => undefined)
        harness.engine.on("restart_loop", () => ({ ok: true, action: "restarted", session: "s-new" }))
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ restart loop ]")
            await settle()

            // Assert
            const call = harness.engine.calls.find((item) => item.method === "restart_loop")
            expect(call?.params).not.toHaveProperty("expected_session")
        } finally {
            mounted.dispose()
        }
    })

    it("reports a failed restart", async () => {
        // Arrange
        const harness = createHarness()
        wireFullBoard(harness)
        harness.engine.on("restart_loop", () => ({
            ok: false,
            action: "failed",
            error: "boom ses_abc123 at /Users/dev/project/.fleet/board.sqlite3",
            next_step: "Run fleet_status.",
        }))
        const mounted = await mount(harness)
        try {
            // Act
            press(mounted.container, "[ restart loop ]")
            await settle()

            // Assert
            expect(harness.toasts.map((toast) => toast.message)).toContain(
                "Fleet loop restart failed. Check Fleet loop status, then try again.",
            )
        } finally {
            mounted.dispose()
        }
    })

    it("hides the board control when no board exists but keeps the palette command", async () => {
        // Arrange
        const harness = createHarness({ withLocation: false, withFeedback: "missing", withBackground: false })
        harness.engine.on("list", () => {
            throw new Error("fleet is not initialized")
        })
        harness.engine.on("status", () => makeStatus())
        harness.engine.on("loop", () => fullLoop)
        const mounted = await mount(harness)
        try {
            // Act
            const present = text(mounted.container).includes("[ restart loop ]")

            // Assert
            expect(present).toBe(false)
            expect(command(harness, "oc-fleet.restartLoop")).toBeDefined()
        } finally {
            mounted.dispose()
        }
    })
})

// Direct TUI attachment boundary tests.
/** Fixture that runs the detached runner and captures its child error listener. */
function detachedRunnerErrorListener(): ((error: Error) => void) | undefined {
    let listener: ((error: Error) => void) | undefined
    tuiModule.detachedRunner(() => ({
        on: (_event: "error", handler: (error: Error) => void) => {
            listener = handler
        },
        unref: () => {},
    }))("missing-opener", ["/repo/file.png"])
    return listener
}

describe("TUI attachment boundary", () => {
    it("spawns detached and unreferences", () => {
        // Arrange
        const unref = vi.fn()
        const spawnProcess = vi.fn(() => ({ on: vi.fn(), unref }))

        // Act
        tuiModule.detachedRunner(spawnProcess)("open", ["/repo/file.png"])

        // Assert
        expect(spawnProcess).toHaveBeenCalledWith("open", ["/repo/file.png"], {
            detached: true,
            stdio: "ignore",
        })
        expect(unref).toHaveBeenCalledOnce()
    })

    it("registers a child error listener", () => {
        // Arrange
        const on = vi.fn()
        const spawnProcess = vi.fn(() => ({ on, unref: vi.fn() }))

        // Act
        tuiModule.detachedRunner(spawnProcess)("open", ["/repo/file.png"])

        // Assert
        expect(on).toHaveBeenCalledWith("error", expect.any(Function))
    })

    it("swallows a child spawn error", () => {
        // Arrange
        const listener = detachedRunnerErrorListener()

        // Act
        let thrown: unknown
        try {
            listener?.(new Error("ENOENT"))
        } catch (error) {
            thrown = error
        }

        // Assert
        expect(thrown).toBeUndefined()
    })

    it("reads a local attachment", async () => {
        // Arrange
        const directory = await mkdtemp(join(tmpdir(), "fleet-attachment-"))
        const path = join(directory, "notes.txt")
        await writeFile(path, "hi")

        try {
            // Act
            const bytes = await tuiModule.readLocalAttachment(path)

            // Assert
            expect(new TextDecoder().decode(bytes)).toBe("hi")
        } finally {
            await rm(directory, { recursive: true, force: true })
        }
    })

    it("rejects an oversize file before reading it", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const reader = tuiModule.localAttachmentReader({ size: async () => 11, read }, 10)

        // Act
        const act = reader("/repo/big.bin")

        // Assert
        await expect(act).rejects.toThrow("attachment is 11 bytes; the limit is 10 bytes")
        expect(read).not.toHaveBeenCalled()
    })

    it("reads a file within the limit", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([7]))
        const reader = tuiModule.localAttachmentReader({ size: async () => 10, read }, 10)

        // Act
        const bytes = await reader("/repo/small.bin")

        // Assert
        expect([...bytes]).toEqual([7])
    })

    // The documented attachment limit is 10 MiB. These collaboration cases
    // exercise the default reader settings through the owned size/read ports.
    it("default reader accepts an attachment at the documented 10 MiB limit", async () => {
        // Arrange
        const documentedLimitBytes = 10 * 1024 * 1024
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const reader = tuiModule.localAttachmentReader({ size: async () => documentedLimitBytes, read })

        // Act
        const bytes = await reader("/repo/limit.bin")

        // Assert
        expect([...bytes]).toEqual([1])
        expect(read).toHaveBeenCalledWith("/repo/limit.bin")
    })

    it("default reader rejects an attachment one byte over the documented 10 MiB limit before reading", async () => {
        // Arrange
        const documentedLimitBytes = 10 * 1024 * 1024
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const reader = tuiModule.localAttachmentReader({ size: async () => documentedLimitBytes + 1, read })

        // Act
        const act = reader("/repo/over-limit.bin")

        // Assert
        await expect(act).rejects.toThrow(
            `attachment is ${documentedLimitBytes + 1} bytes; the limit is ${documentedLimitBytes} bytes`,
        )
        expect(read).not.toHaveBeenCalled()
    })
})
