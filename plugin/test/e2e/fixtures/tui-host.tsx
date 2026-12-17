/** @jsxImportSource @opentui/solid */
import type { JSX } from "solid-js"
import { For, Show, createSignal } from "solid-js"
import { createMutable } from "solid-js/store"
import { createCliRenderer } from "@opentui/core"
import { render } from "@opentui/solid"
import { PluginContextProvider } from "@opencode/plugin/tui"
import plugin from "../../../src/tui.tsx"
import type {
    BoardStatus,
    BoardTask,
    LoopInfo,
    LoopState,
    QuotaPlan,
    Stats,
    SyncStatus,
} from "../../../src/tui-types.ts"

type TuiContext = Parameters<typeof plugin.setup>[0]

type PanelInput = {
    name: string
    sessionID: string
    width: number
    presentation: "panel" | "fullscreen"
    focused: boolean
    focus: () => void
    close: () => void
    toggleFullscreen: () => void
}

type SlotClaim = {
    render: (panel: PanelInput) => JSX.Element
}

type KeyCommand = {
    id?: string
    bind?: false | string
    enabled?: boolean | (() => boolean)
    run: (input?: string, event?: unknown) => void | false | Promise<void>
}

type KeyLayer = {
    mode?: string
    enabled?: boolean | (() => boolean)
    priority?: number
    commands?: readonly KeyCommand[]
}

type KeyEventLike = {
    name: string
    sequence: string
    eventType?: string
}

type DialogOption = {
    title: string
    value: string
}

type SelectDialog = {
    title: string
    options: DialogOption[]
    resolve: (value: string | undefined) => void
}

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

function rpcHandler(method: string, params?: Record<string, unknown>): unknown {
    switch (method) {
        case "list":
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

function createEngine() {
    return {
        call: async (input: { root: string; method: string; params?: Record<string, unknown> }) => ({
            result: rpcHandler(input.method, input.params),
        }),
        ensure: async () => ({ initialized: true }),
        loop: async () => loopInfo,
        tick: async () => ({ started: false }),
        pause: async () => ({ paused: false }),
        resume: async () => ({}),
    }
}

function enabled(value: boolean | (() => boolean) | undefined): boolean {
    if (typeof value === "function") return value()
    return value !== false
}

function normalizeKeyName(key: KeyEventLike): string {
    const name = key.name.toLowerCase()
    return name === "return" ? "enter" : name
}

function bindMatches(key: KeyEventLike, bind: string | false | undefined): boolean {
    if (typeof bind !== "string") return false
    const wanted = bind.toLowerCase()
    const name = normalizeKeyName(key)
    if (name === wanted) return true
    return wanted.length === 1 && key.sequence.toLowerCase() === wanted
}

function DialogOverlay(props: {
    dialog: () => SelectDialog | undefined
    index: () => number
    onChoose: (value: string) => void
    onDismiss: () => void
    cols: number
    rows: number
}) {
    return (
        <Show when={props.dialog()}>
            {(active) => (
                <box
                    position="absolute"
                    left={0}
                    top={0}
                    width={props.cols}
                    height={props.rows}
                    zIndex={100}
                    backgroundColor="#000000"
                    onMouseUp={props.onDismiss}
                >
                    <box
                        position="absolute"
                        left={Math.max(1, Math.floor((props.cols - 52) / 2))}
                        top={4}
                        width={52}
                        height={active().options.length + 4}
                        border
                        borderColor="#00ffff"
                        backgroundColor="#202020"
                        flexDirection="column"
                        padding={1}
                    >
                        <text fg="#ffffff">{active().title}</text>
                        <For each={active().options}>
                            {(option, index) => (
                                <text
                                    fg={props.index() === index() ? "#00ffff" : "#ffffff"}
                                    onMouseUp={() => props.onChoose(option.value)}
                                >
                                    {`${props.index() === index() ? "›" : " "} ${option.title}`}
                                </text>
                            )}
                        </For>
                    </box>
                </box>
            )}
        </Show>
    )
}

async function main(): Promise<void> {
    const cols = Number(process.env.TUI_HOST_COLS ?? 150)
    const rows = Number(process.env.TUI_HOST_ROWS ?? 45)
    const renderer = await createCliRenderer({
        width: cols,
        height: rows,
        useMouse: true,
        enableMouseMovement: false,
        exitOnCtrlC: false,
        useKittyKeyboard: null,
        screenMode: "alternate-screen",
    })

    const [dialog, setDialog] = createSignal<SelectDialog | undefined>()
    const [dialogIndex, setDialogIndex] = createSignal(0)
    const finishDialog = (value: string | undefined) => {
        const active = dialog()
        if (!active) return
        setDialog(undefined)
        active.resolve(value)
    }

    const keyLayers: Array<() => KeyLayer> = []
    const engine = createEngine()
    const stores = new Map<string, object>()
    const slotClaims: SlotClaim[] = []

    const context = {
        options: {},
        location: { directory: "/repo" },
        app: { version: "0.0.0", channel: "test" },
        renderer,
        client: {
            rpc: () => engine,
            session: {
                inbox: {
                    list: async () => [],
                    cancel: async () => ({}),
                },
            },
        },
        data: {
            location: { default: () => ({ directory: "/repo" }) },
        },
        attention: {
            notify: async () => ({ ok: true, notification: false, sound: false, skipped: "focused" }),
        },
        theme: {
            background: { base: "#101010" },
            text: {
                base: "#ffffff",
                muted: "#888888",
                feedback: {
                    info: { base: "#00ffff" },
                    error: { base: "#ff0000" },
                    warning: { base: "#ffff00" },
                    success: { base: "#00ff00" },
                },
            },
        },
        themeMode: "dark",
        markdown: {
            registerCodeBlockRenderer: () => () => {},
            registerInlineMathRenderer: () => () => {},
        },
        keymap: {
            layer: (factory: () => KeyLayer) => {
                keyLayers.push(factory)
            },
        },
        storage: {
            store: <Value extends object>(key: string, options: { initial: Value }) => {
                let value = stores.get(key) as Value | undefined
                if (!value) {
                    value = createMutable(structuredClone(options.initial))
                    stores.set(key, value)
                }
                const current = value
                return [
                    current,
                    async (mutation: (draft: Value) => void) => {
                        mutation(current)
                    },
                ] as const
            },
            memory: <Value extends object>(_key: string, options: { initial: Value }) => {
                const value = createMutable(structuredClone(options.initial))
                return [
                    value,
                    (mutation: (draft: Value) => void) => {
                        mutation(value)
                    },
                ] as const
            },
        },
        ui: {
            toast: { show: () => {} },
            format: { path: (value: string) => value },
            dialog: {
                show: () => {},
                set: () => {},
                clear: () => finishDialog(undefined),
                alert: async () => {},
                confirm: async () => undefined,
                prompt: async () => undefined,
                select: <Value,>(options: {
                    title: string
                    options: ReadonlyArray<{ title: string; value: Value }>
                    current?: Value
                }): Promise<Value | undefined> =>
                    new Promise((resolve) => {
                        const currentIndex = options.options.findIndex((option) => option.value === options.current)
                        setDialogIndex(currentIndex >= 0 ? currentIndex : 0)
                        setDialog({
                            title: options.title,
                            options: options.options.map((option) => ({
                                title: option.title,
                                value: String(option.value),
                            })),
                            resolve: (value) => resolve(value as Value | undefined),
                        })
                    }),
            },
            router: {
                register: () => () => {},
                current: () => ({ type: "session", sessionID: "s-1" }),
                navigate: () => {},
            },
            panel: {
                open: () => true,
                close: () => {},
                current: () => ({ name: "oc-fleet.board", sessionID: "s-1" }),
            },
            tabs: {
                enabled: () => false,
                list: () => [],
                open: () => false,
                focus: () => true,
                move: () => false,
                close: () => false,
            },
            model: {
                current: () => undefined,
                variant: {
                    list: () => [],
                    set: () => false,
                },
            },
            slot: (claim: SlotClaim) => {
                slotClaims.push(claim)
                return () => {}
            },
        },
    } as unknown as TuiContext

    const dispatchKey = (key: KeyEventLike): void => {
        const layers = keyLayers
            .map((factory) => factory())
            .filter((layer) => enabled(layer.enabled))
            .sort((left, right) => (right.priority ?? 0) - (left.priority ?? 0))
        for (const layer of layers) {
            for (const command of layer.commands ?? []) {
                if (!enabled(command.enabled)) continue
                if (!bindMatches(key, command.bind)) continue
                void Promise.resolve(command.run(undefined)).catch(() => undefined)
                return
            }
        }
    }

    renderer.keyInput.on("keypress", (key) => {
        if (key.eventType && key.eventType !== "press") return
        const active = dialog()
        if (active) {
            if (key.name === "up") {
                setDialogIndex((current) => (current - 1 + active.options.length) % active.options.length)
                return
            }
            if (key.name === "down") {
                setDialogIndex((current) => (current + 1) % active.options.length)
                return
            }
            if (key.name === "return" || key.name === "enter") {
                const choice = active.options[dialogIndex()]?.value
                finishDialog(choice)
                return
            }
            if (key.name === "escape") {
                finishDialog(undefined)
                return
            }
            return
        }
        dispatchKey(key)
    })

    await plugin.setup(context)
    const claim = slotClaims[0]
    if (!claim) throw new Error("the plugin did not claim the session.panel slot")
    const panel: PanelInput = {
        name: "oc-fleet.board",
        sessionID: "s-1",
        width: cols,
        presentation: "panel",
        focused: true,
        focus: () => {},
        close: () => {},
        toggleFullscreen: () => {},
    }

    await render(
        () => (
            <box width={cols} height={rows} flexDirection="column">
                <PluginContextProvider value={context}>{claim.render(panel)}</PluginContextProvider>
                <DialogOverlay
                    dialog={dialog}
                    index={dialogIndex}
                    onChoose={(value) => finishDialog(value)}
                    onDismiss={() => finishDialog(undefined)}
                    cols={cols}
                    rows={rows}
                />
            </box>
        ),
        renderer,
    )

    let shuttingDown = false
    const shutdown = async () => {
        if (shuttingDown) return
        shuttingDown = true
        renderer.destroy()
        try {
            await renderer.closed
        } catch {
            // The renderer is already gone when shutdown races with a closed stream.
        }
        process.exit(0)
    }
    process.on("SIGTERM", () => void shutdown())
    process.on("SIGINT", () => void shutdown())
    process.on("SIGHUP", () => void shutdown())
}

main().catch((error: unknown) => {
    console.error(error)
    process.exit(1)
})
