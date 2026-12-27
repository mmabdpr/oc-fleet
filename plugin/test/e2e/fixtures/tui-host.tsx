/** @jsxImportSource @opentui/solid */
import { createMemo, createSignal, getOwner, onCleanup, onMount, Show } from "solid-js"
import { createStore, produce, unwrap, type Store } from "solid-js/store"
import { CliRenderEvents, createCliRenderer, type CliRenderer, type CliRendererFrameEvent } from "@opentui/core"
import { render } from "@opentui/solid"
import { OpenCode } from "@opencode/client"
import type { Context, Route, Storage } from "@opencode/plugin/tui/context"
import { renameSync, writeFileSync } from "node:fs"
import plugin from "../../../src/tui.tsx"
import {
    createBoardDataPort,
    createBoardFetch,
    createWorkflowBoardPort,
    type BoardDataPort,
    type WorkflowBoardSnapshot,
} from "../harness/board-data.ts"
import { SYNC_ACK } from "../harness/sync.ts"
import {
    ClipboardProvider,
    ConfigProvider,
    DialogProvider,
    Keymap,
    PanelHost,
    PanelProvider,
    PluginSlotProvider,
    ThemeProvider,
    ToastProvider,
    createPluginContext,
    resolveConfig,
    resolveSlots,
    useDialog,
    usePanel,
    useThemes,
    useToast,
    type HostDispose,
    type HostKeymapState,
    type HostLocal,
    type HostPanel,
    type HostPluginContextValue,
    type HostRegisteredSlot,
    type HostRegistry,
    type HostServices,
    type HostSessionTabs,
    type HostSlotClaim,
    type HostSlotRender,
    type HostThemes,
    type HostToast,
} from "./opencode-host/host.js"

function isHostRegisteredSlot(value: unknown): value is HostRegisteredSlot {
    if (typeof value !== "object" || value === null) return false
    return "placement" in value && "render" in value
}

type ToastSnapshot = {
    readonly currentToast?: {
        readonly title?: string
        readonly message: string
        readonly variant?: string
    } | null
}

function HarnessToast(props: { cols: number }) {
    const toast = useToast() as HostToast & ToastSnapshot
    return (
        <Show when={toast.currentToast}>
            {(current) => (
                <box position="absolute" left={1} bottom={1} width={props.cols - 2}>
                    <text wrapMode="word">
                        {`${current().title ? `${current().title}: ` : ""}${current().message}`}
                    </text>
                </box>
            )}
        </Show>
    )
}

function createMemoryStorage(): Storage {
    const stores = new Map<string, unknown>()
    const memories = new Map<string, unknown>()
    return {
        store<Value extends object>(key: string, options: { readonly initial: Value }) {
            const existing = stores.get(key) as
                readonly [Store<Value>, (mutation: (draft: Value) => void) => Promise<void>] | undefined
            if (existing) return existing
            const [state, setState] = createStore(options.initial)
            const entry = [
                state,
                async (mutation: (draft: Value) => void) => {
                    setState(produce(mutation))
                },
            ] as const
            stores.set(key, entry)
            return entry
        },
        memory<Value extends object>(key: string, options: { readonly initial: Value }) {
            const existing = memories.get(key) as
                readonly [Store<Value>, (mutation: (draft: Value) => void) => void] | undefined
            if (existing) return existing
            const [state, setState] = createStore(options.initial)
            const entry = [
                state,
                (mutation: (draft: Value) => void) => {
                    setState(produce(mutation))
                },
            ] as const
            memories.set(key, entry)
            return entry
        },
    }
}

function createRouteHost(initialSessionID: string) {
    const [route, setRoute] = createSignal<Route>({ type: "session", sessionID: initialSessionID })
    return {
        data: route,
        navigate(destination: Parameters<NonNullable<HostServices["route"]["navigate"]>>[0]) {
            if (destination.type === "plugin" && "id" in destination) {
                setRoute(destination)
                return
            }
            if (destination.type === "plugin") {
                setRoute({ ...destination, id: "oc-fleet.tui" })
                return
            }
            setRoute(destination)
        },
    }
}

function createSessionTabsHost(): HostSessionTabs {
    return {
        enabled: () => false,
        tabs: () => [],
        status: () => ({}),
        current: () => undefined,
        open: () => {},
        select: () => {},
        move: () => {},
        close: () => {},
    }
}

function createLocalHost(): HostLocal {
    return {
        model: {
            selection: () => undefined,
            variant: {
                list: () => [],
                set: () => {},
            },
        },
    }
}

function HarnessApp(props: {
    renderer: CliRenderer
    cols: number
    rows: number
    initialSessionID: string
    fetchImpl: (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>
    command?: string
    view?: string
}) {
    const dialog = useDialog()
    const toast = useToast()
    const keymap = Keymap.use()
    const shortcuts = Keymap.useShortcuts()
    const keymapState = Keymap.useState()
    const themes = useThemes()
    const panels = usePanel()
    panels.setWidth(props.cols)

    const routeHost = createRouteHost(props.initialSessionID)
    const client = OpenCode.make({
        baseUrl: "http://tui-host.test",
        fetch: props.fetchImpl,
    })
    const themesHost: HostThemes = {
        get current() {
            return themes.current
        },
        mode: () => themes.mode(),
    }
    const toastHost: HostToast = {
        show(options) {
            toast.show(options)
        },
    }

    const [registrations, setRegistrations] = createStore<{
        "oc-fleet.tui": {
            active: boolean
            slots: Record<string, HostRegisteredSlot>
        }
    }>({
        "oc-fleet.tui": { active: true, slots: {} },
    })
    const [mounted, setMounted] = createStore<Record<string, number>>({})
    const registerSlot = (slotPath: string) => {
        setMounted(slotPath, (count) => (count ?? 0) + 1)
        return () =>
            setMounted(
                produce((counts) => {
                    const count = counts[slotPath]
                    if (count && count > 1) counts[slotPath] = count - 1
                    else delete counts[slotPath]
                }),
            )
    }
    const slotItems = new WeakMap<HostSlotRender, HostSlotClaim>()
    const claims = createMemo(() =>
        Object.entries(registrations["oc-fleet.tui"].slots).map(([key, slot]) => {
            const cached = slotItems.get(slot.render)
            if (cached) return cached
            const item: HostSlotClaim = {
                key: `oc-fleet.tui/${key}`,
                plugin: "oc-fleet.tui",
                placement: unwrap(slot.placement),
                render: slot.render,
            }
            slotItems.set(slot.render, item)
            return item
        }),
    )
    const resolved = createMemo(() => resolveSlots({ paths: new Set(Object.keys(mounted)), claims: claims() }))
    const registry: HostRegistry = {
        has(kind, name) {
            return kind === "slots" && Boolean(registrations["oc-fleet.tui"].slots[name])
        },
        set(kind, name, value) {
            if (kind !== "slots" || !isHostRegisteredSlot(value)) return
            setRegistrations("oc-fleet.tui", "slots", name, () => value)
        },
        remove(kind, name) {
            if (kind !== "slots") return
            setRegistrations(
                produce((draft) => {
                    delete draft["oc-fleet.tui"].slots[name]
                }),
            )
        },
        active() {
            return registrations["oc-fleet.tui"].active
        },
    }
    const panelHost: HostPanel = {
        release(pluginID) {
            panels.release(pluginID)
        },
        open(target, presentation) {
            panels.open(target, presentation)
        },
        current() {
            return panels.current()
        },
    }
    const host: HostServices = {
        owner: getOwner(),
        renderer: props.renderer,
        client: { api: client },
        data: {
            location: { default: () => ({ directory: "/repo" }) },
            session: { root: (sessionID) => sessionID, get: () => undefined },
        },
        route: {
            get data() {
                return routeHost.data()
            },
            navigate: (destination) => routeHost.navigate(destination),
        },
        keymap,
        shortcuts,
        keymapState: keymapState satisfies HostKeymapState,
        app: { version: "0.0.0", channel: "test" },
        paths: { home: "/home/test" },
        location: { current: { directory: "/repo" } },
        themes: themesHost,
        dialog,
        toast: toastHost,
        attention: {
            notify: async () => ({ ok: true, notification: false, sound: false, skipped: "focused" }),
        },
        storage: createMemoryStorage(),
        sessionTabs: createSessionTabsHost(),
        panel: panelHost,
        local: createLocalHost(),
    }
    const owned: HostDispose[] = []
    const context: Context = createPluginContext({
        host,
        id: "oc-fleet.tui",
        options: {},
        owned,
        registry,
    })
    void Promise.resolve(plugin.setup(context)).catch((error: unknown) => {
        console.error(error)
        process.exit(1)
    })
    if (!context.ui.panel.open("oc-fleet.board", { presentation: "panel" })) {
        throw new Error("the host refused to open the board panel")
    }
    if (process.env.TUI_HOST_ACTION === "glossary") {
        const timer = setInterval(() => {
            if (!keymapState.commands().some((command) => command.id === "oc-fleet.open")) return
            clearInterval(timer)
            keymap.dispatch("oc-fleet.open", "glossary")
        }, 10)
        onCleanup(() => clearInterval(timer))
    }
    if (process.env.TUI_HOST_ACTION === "inbox") {
        // Model the Inbox/home-route layout: switch the board to the popup
        // presentation while a session route can open it, then navigate home
        // so the popup remains visible on the home route.
        const timer = setInterval(() => {
            if (!keymapState.commands().some((command) => command.id === "oc-fleet.view")) return
            clearInterval(timer)
            keymap.dispatch("oc-fleet.view")
            const routeTimer = setInterval(() => {
                if (!panels.current() || panels.presentation() !== "fullscreen") return
                clearInterval(routeTimer)
                routeHost.navigate({ type: "home" })
                if (!props.command) return
                const commandTimer = setInterval(() => {
                    if (!keymapState.commands().some((command) => command.id === "oc-fleet.open")) return
                    clearInterval(commandTimer)
                    keymap.dispatch("oc-fleet.open", props.command)
                }, 10)
                onCleanup(() => clearInterval(commandTimer))
            }, 10)
            onCleanup(() => clearInterval(routeTimer))
        }, 10)
        onCleanup(() => clearInterval(timer))
    }
    onMount(() => {
        const timer = setTimeout(() => {
            if (process.env.TUI_HOST_ACTION === "inbox") return
            if (props.view === "popup") keymap.dispatch("oc-fleet.view")
            if (props.command) keymap.dispatch("oc-fleet.open", props.command)
        }, 0)
        owned.push(async () => clearTimeout(timer))
    })
    const pluginValue: HostPluginContextValue = { slots: { register: registerSlot, resolved } }
    return (
        <PluginSlotProvider value={pluginValue}>
            <box width={props.cols} height={props.rows} flexDirection="column">
                <Show keyed when={panels.current()}>
                    {(panel) => (
                        <PanelHost
                            panel={panel}
                            width={props.cols}
                            focused={true}
                            onFocus={() => {}}
                            onTarget={(node) => node?.focus()}
                        />
                    )}
                </Show>
                <box position="absolute" top={0} right={1}>
                    <text>{`[ host panel: ${panels.current() ? panels.presentation() : "closed"} ]${
                        process.env.TUI_HOST_ACTION === "inbox" && routeHost.data().type === "home"
                            ? " [ host route: home ]"
                            : ""
                    }`}</text>
                </box>
                <HarnessToast cols={props.cols} />
            </box>
        </PluginSlotProvider>
    )
}

async function main() {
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
    const pendingSyncFrames: number[] = []
    renderer.subscribeOsc((sequence) => {
        if (!sequence.includes("oc-fleet-sync")) return
        pendingSyncFrames.push(renderer.frameId)
        renderer.requestRender()
    })
    renderer.on(CliRenderEvents.FRAME, (event: CliRendererFrameEvent) => {
        while (pendingSyncFrames.length > 0 && pendingSyncFrames[0] < event.frameId) {
            pendingSyncFrames.shift()
            process.stdout.write(SYNC_ACK)
        }
    })

    const config = resolveConfig({}, { terminalSuspend: true, environment: {} })
    const clipboard = {
        read: async () => undefined,
        write: async () => {},
    }
    const themeSource = {
        discover: async () => ({}),
        subscribeRefresh: () => () => {},
    }
    const statePath = process.env.TUI_HOST_STATE_PATH
    const persistSnapshot = (snapshot: WorkflowBoardSnapshot) => {
        if (!statePath) return
        const temporary = `${statePath}.tmp`
        writeFileSync(temporary, JSON.stringify(snapshot))
        renameSync(temporary, statePath)
    }
    // Interaction and visual suites keep the read-only deterministic port;
    // workflow scenarios opt into the mutable isolated port through a snapshot path.
    const fail = process.env.TUI_HOST_FAIL
    const failureOptions = {
        failModelRecover: fail === "model_recover",
        failLoopRestart: fail === "loop_restart",
        unreadableOverride: fail === "unreadable_config",
    }
    const workflowPort = statePath ? createWorkflowBoardPort(persistSnapshot, failureOptions) : undefined
    if (workflowPort) persistSnapshot(workflowPort.snapshot())
    const fixtureState = process.env.TUI_HOST_STATE ?? "populated"
    const scenario = process.env.TUI_HOST_SCENARIO
    const initialSessionID = scenario === "orchestrator-return" ? "s-loop" : "s-1"
    const loopOverride = scenario ? { session: "s-loop", parent: "s-parent", running: true } : undefined
    const port: BoardDataPort =
        workflowPort ??
        createBoardDataPort({
            state:
                fixtureState === "empty" || fixtureState === "blocked" || fixtureState === "tag-overflow"
                    ? fixtureState
                    : "populated",
            loop: loopOverride,
            ...failureOptions,
        })
    const fetchImpl =
        fixtureState === "loading"
            ? () => new Promise<Response>(() => {})
            : fixtureState === "error"
              ? async () =>
                    new Response(JSON.stringify({ error: { message: "board unavailable" } }), {
                        status: 503,
                        headers: { "content-type": "application/json" },
                    })
              : createBoardFetch(port)
    await render(
        () => (
            <ConfigProvider config={config}>
                <Keymap.Provider config={config}>
                    <ThemeProvider mode="dark" source={themeSource}>
                        <ToastProvider>
                            <ClipboardProvider value={clipboard}>
                                <DialogProvider>
                                    <PanelProvider>
                                        <HarnessApp
                                            renderer={renderer}
                                            cols={cols}
                                            rows={rows}
                                            initialSessionID={initialSessionID}
                                            fetchImpl={fetchImpl}
                                            command={process.env.TUI_HOST_COMMAND}
                                            view={process.env.TUI_HOST_VIEW}
                                        />
                                    </PanelProvider>
                                </DialogProvider>
                            </ClipboardProvider>
                        </ToastProvider>
                    </ThemeProvider>
                </Keymap.Provider>
            </ConfigProvider>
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
    process.stderr.write(`${error instanceof Error ? (error.stack ?? error.message) : String(error)}\n`)
    process.exit(1)
})
