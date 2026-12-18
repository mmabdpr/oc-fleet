/** @jsxImportSource @opentui/solid */
import { createSignal, getOwner } from "solid-js"
import { createStore, produce, type Store } from "solid-js/store"
import { CliRenderEvents, createCliRenderer, type CliRenderer } from "@opentui/core"
import { render } from "@opentui/solid"
import { OpenCode } from "@opencode/client"
import type { Context, PanelInput, Route, Storage } from "@opencode/plugin/tui/context"
import plugin from "../../../src/tui.tsx"
import { createBoardDataPort, createBoardFetch, type BoardDataPort } from "../harness/board-data.ts"
import { SYNC_ACK } from "../harness/sync.ts"
import {
    ClipboardProvider,
    ConfigProvider,
    DialogProvider,
    Keymap,
    ThemeProvider,
    ToastProvider,
    createPluginContext,
    resolveConfig,
    useDialog,
    useThemes,
    useToast,
    type HostDispose,
    type HostKeymapState,
    type HostLocal,
    type HostPanel,
    type HostRegisteredSlot,
    type HostRegistry,
    type HostServices,
    type HostSessionTabs,
    type HostThemes,
    type HostToast,
} from "./opencode-host/host.js"

function isHostRegisteredSlot(value: unknown): value is HostRegisteredSlot {
    if (typeof value !== "object" || value === null) return false
    return "placement" in value && "render" in value
}

function createSlotRegistry() {
    const slots = new Map<string, HostRegisteredSlot>()
    const registry: HostRegistry = {
        has(kind, name) {
            return kind === "slots" && slots.has(name)
        },
        set(kind, name, value) {
            if (kind === "slots" && isHostRegisteredSlot(value)) slots.set(name, value)
        },
        remove(kind, name) {
            if (kind === "slots") slots.delete(name)
        },
        active() {
            return true
        },
    }
    return {
        registry,
        firstSlot(): HostRegisteredSlot | undefined {
            return slots.values().next().value
        },
    }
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

function createRouteHost() {
    const [route, setRoute] = createSignal<Route>({ type: "session", sessionID: "s-1" })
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

function createPanelHost(): HostPanel {
    let panel: { readonly plugin: string; readonly name: string; readonly sessionID: string } | undefined
    return {
        release(pluginID) {
            if (panel?.plugin === pluginID) panel = undefined
        },
        open(target, presentation) {
            void presentation
            panel = target
        },
        current() {
            return panel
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

function HarnessApp(props: { renderer: CliRenderer; cols: number; rows: number; port: BoardDataPort }) {
    const dialog = useDialog()
    const toast = useToast()
    const keymap = Keymap.use()
    const shortcuts = Keymap.useShortcuts()
    const keymapState = Keymap.useState()
    const themes = useThemes()
    const routeHost = createRouteHost()
    const registry = createSlotRegistry()
    const client = OpenCode.make({
        baseUrl: "http://tui-host.test",
        fetch: createBoardFetch(props.port),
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
        panel: createPanelHost(),
        local: createLocalHost(),
    }
    const owned: HostDispose[] = []
    const context: Context = createPluginContext({
        host,
        id: "oc-fleet.tui",
        options: {},
        owned,
        registry: registry.registry,
    })
    void Promise.resolve(plugin.setup(context)).catch((error: unknown) => {
        console.error(error)
        process.exit(1)
    })
    const claim = registry.firstSlot()
    if (!claim) throw new Error("the plugin did not claim the session.panel slot")
    const panel: PanelInput = {
        name: "oc-fleet.board",
        sessionID: "s-1",
        width: props.cols,
        presentation: "panel",
        focused: true,
        focus: () => {},
        close: () => {},
        toggleFullscreen: () => {},
    }
    return (
        <box width={props.cols} height={props.rows} flexDirection="column">
            {claim.render(panel)}
        </box>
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
    let pendingSync = false
    renderer.subscribeOsc((sequence) => {
        if (sequence.includes("oc-fleet-sync")) {
            pendingSync = true
            renderer.requestRender()
        }
    })
    renderer.on(CliRenderEvents.FRAME, () => {
        if (!pendingSync) return
        pendingSync = false
        process.stdout.write(SYNC_ACK)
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
    const port = createBoardDataPort()
    await render(
        () => (
            <ConfigProvider config={config}>
                <Keymap.Provider config={config}>
                    <ThemeProvider mode="dark" source={themeSource}>
                        <ToastProvider>
                            <ClipboardProvider value={clipboard}>
                                <DialogProvider>
                                    <HarnessApp renderer={renderer} cols={cols} rows={rows} port={port} />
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
