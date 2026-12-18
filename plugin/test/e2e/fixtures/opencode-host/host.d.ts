import type { JSX } from "solid-js"
import type { Owner } from "solid-js"
import type { CliRenderer } from "@opentui/core"
import type { OpenCodeClient } from "@opencode/client"
import type { ResolvedTheme } from "@opencode/theme/tui"
import type {
    App,
    Attention,
    Context,
    Destination,
    KeymapActive,
    KeymapCommand,
    KeymapPending,
    PanelInput,
    PanelPresentation,
    Route,
    SlotMap,
    SlotPath,
    Storage,
} from "@opencode/plugin/tui/context"

export type HostDialog = {
    replace(render: () => JSX.Element, onClose?: () => void): void
    setSize(size: "medium" | "large" | "xlarge"): void
    setCentered(centered: boolean): void
    clear(): void
}

export type HostToast = {
    show(options: {
        readonly title?: string
        readonly message: string
        readonly variant?: "info" | "success" | "warning" | "error"
        readonly duration?: number
        readonly sessionID?: string
        readonly action?: { readonly label: string; readonly run: () => void }
    }): void
}

export type HostThemes = {
    readonly current: ResolvedTheme
    mode(): "dark" | "light"
}

export type HostKeymap = {
    dispatch(id: string, input?: string): void
    readonly mode: {
        current(): string
        push(mode: string): () => void
    }
}

export type HostShortcuts = {
    list(id: string): readonly string[]
}

export type HostKeymapState = {
    commands(): readonly KeymapCommand[]
    pending(): readonly KeymapPending[]
    active(): readonly KeymapActive[]
}

export type HostPanel = {
    release(pluginID: string): void
    open(
        target: { readonly plugin: string; readonly name: string; readonly sessionID: string },
        presentation?: PanelPresentation,
    ): void
    current(): { readonly plugin: string; readonly name: string; readonly sessionID: string } | undefined
}

export type HostSessionTabs = {
    enabled(): boolean
    tabs(): readonly { readonly sessionID: string; readonly title?: string }[]
    status(sessionID: string): {
        readonly attention?: boolean
        readonly busy?: boolean
        readonly unread?: "activity" | "error"
    }
    current(): string | undefined
    open(sessionID: string): void
    select(sessionID: string): void
    move(sessionID: string, index: number): void
    close(sessionID: string): void
}

export type HostLocal = {
    readonly model: {
        selection(): { readonly providerID: string; readonly modelID: string; readonly variant?: string } | undefined
        readonly variant: {
            list(): readonly string[]
            set(variant: string | undefined): void
        }
    }
}

export type HostServices = {
    readonly owner: Owner | null
    readonly renderer: CliRenderer
    readonly client: { readonly api: OpenCodeClient }
    readonly data: {
        readonly location: { default(): { readonly directory: string } }
        readonly session: { root(sessionID: string): string; get(sessionID: string): unknown }
    }
    readonly route: { readonly data: Route; navigate(destination: Destination): void }
    readonly keymap: HostKeymap
    readonly shortcuts: HostShortcuts
    readonly keymapState: HostKeymapState
    readonly app: App
    readonly paths: { readonly home: string }
    readonly location: { readonly current: { readonly directory: string } | undefined }
    readonly themes: HostThemes
    readonly dialog: HostDialog
    readonly toast: HostToast
    readonly attention: Attention
    readonly storage: Storage
    readonly sessionTabs: HostSessionTabs
    readonly panel?: HostPanel
    readonly local: HostLocal
}

export type HostRegisteredSlot = {
    readonly placement: {
        readonly kind: "prepend" | "append" | "before" | "after" | "replace"
        readonly target: string
    }
    render(input: PanelInput): JSX.Element
}

export type HostRegistry = {
    has(kind: string, name: string): boolean
    set(kind: string, name: string, value: unknown): void
    remove(kind: string, name: string): void
    active(): boolean
}

export type HostDispose = () => Promise<void>

export function createPluginContext(input: {
    host: HostServices
    id: string
    options: Readonly<Record<string, unknown>> | undefined
    owned: HostDispose[]
    registry: HostRegistry
}): Context

export type ResolvedConfig = {
    readonly keybinds: {
        get(command: string): readonly unknown[]
    }
    readonly leader?: { readonly timeout: number }
}

export function resolveConfig(
    input: Record<string, unknown>,
    options: { terminalSuspend: boolean; environment?: Readonly<Record<string, string | undefined>> },
): ResolvedConfig

export function ConfigProvider(props: { config: ResolvedConfig; children?: JSX.Element }): JSX.Element
export function ThemeProvider(props: {
    mode: "dark" | "light"
    source: {
        discover(): Promise<Record<string, unknown>>
        subscribeRefresh?(refresh: () => void): () => void
    }
    children?: JSX.Element
}): JSX.Element
export function ToastProvider(props: { children?: JSX.Element }): JSX.Element
export function ClipboardProvider(props: {
    value: {
        read(): Promise<{ readonly data: string; readonly mime: string } | undefined>
        write(text: string): Promise<void>
    }
    children?: JSX.Element
}): JSX.Element
export function DialogProvider(props: { children?: JSX.Element }): JSX.Element

export function useDialog(): HostDialog
export function useToast(): HostToast
export function useThemes(): HostThemes

export const Keymap: {
    Provider(props: { config: ResolvedConfig; children?: JSX.Element }): JSX.Element
    use(): HostKeymap
    useShortcuts(): HostShortcuts
    useState(): HostKeymapState
}

export type { Context, PanelInput, SlotMap, SlotPath }
