import type { JSX, Owner, ParentProps } from "solid-js"
import type { BoxRenderable, CliRenderer } from "@opentui/core"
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

export interface HostDialog {
    replace(render: () => JSX.Element, onClose?: () => void): void
    setSize(size: "medium" | "large" | "xlarge"): void
    setCentered(centered: boolean): void
    clear(): void
}

export interface HostToast {
    show(options: {
        readonly title?: string
        readonly message: string
        readonly variant?: "info" | "success" | "warning" | "error"
        readonly duration?: number
        readonly sessionID?: string
        readonly action?: { readonly label: string; readonly run: () => void }
    }): void
}

export interface HostThemes {
    readonly current: ResolvedTheme
    mode(): "dark" | "light"
}

export interface HostKeymap {
    dispatch(id: string, input?: string): void
    readonly mode: {
        current(): string
        push(mode: string): () => void
    }
}

export interface HostShortcuts {
    list(id: string): readonly string[]
}

export interface HostKeymapState {
    commands(): readonly KeymapCommand[]
    pending(): readonly KeymapPending[]
    active(): readonly KeymapActive[]
}

export interface HostPanelTarget {
    readonly plugin: string
    readonly name: string
    readonly sessionID: string
}

export interface HostPanel {
    release(pluginID: string): void
    open(target: HostPanelTarget, presentation?: PanelPresentation): void
    current(): HostPanelTarget | undefined
}

export interface HostPanelState {
    current(): HostPanelTarget | undefined
    width(): number
    canSplit(): boolean
    presentation(): PanelPresentation
    setWidth(width: number): void
    open(target: HostPanelTarget, presentation?: PanelPresentation): void
    close(): void
    release(plugin: string): void
    toggleFullscreen(): void
}

export interface HostSessionTabs {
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

export interface HostLocal {
    readonly model: {
        selection(): { readonly providerID: string; readonly modelID: string; readonly variant?: string } | undefined
        readonly variant: {
            list(): readonly string[]
            set(variant: string | undefined): void
        }
    }
}

export interface HostServices {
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

export interface HostSlotPlacement {
    readonly kind: "prepend" | "append" | "before" | "after" | "replace"
    readonly target: string
}

export type HostSlotRender = (input: PanelInput) => JSX.Element

export interface HostRegisteredSlot {
    readonly placement: HostSlotPlacement
    readonly render: HostSlotRender
}

export interface HostSlotClaim {
    readonly key: string
    readonly plugin: string
    readonly placement: HostSlotPlacement
    readonly render: HostSlotRender
}

export interface HostSlotted {
    readonly before: readonly HostSlotClaim[]
    readonly prepend: readonly HostSlotClaim[]
    readonly append: readonly HostSlotClaim[]
    readonly after: readonly HostSlotClaim[]
    readonly replace?: HostSlotClaim
}

export interface HostResolvedSlots {
    readonly slotted: ReadonlyMap<string, HostSlotted>
    readonly suppressed: readonly unknown[]
    readonly degraded: readonly unknown[]
}

export interface HostPluginContextValue {
    readonly slots: {
        readonly register: (path: string) => () => void
        readonly resolved: () => HostResolvedSlots
    }
}

export interface HostRegistry {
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

export interface ResolvedConfig {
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
export function PanelProvider(props: ParentProps): JSX.Element

export function useDialog(): HostDialog
export function useToast(): HostToast
export function useThemes(): HostThemes
export function usePanel(): HostPanelState

export function PanelHost(props: {
    panel: HostPanelTarget
    width: number
    focused: boolean
    onFocus: () => void
    onTarget: (node: BoxRenderable | undefined) => void
}): JSX.Element

export function PluginSlotProvider(props: ParentProps<{ value: HostPluginContextValue }>): JSX.Element
export function Slot(props: ParentProps<{ path: string; input?: unknown }>): JSX.Element

export function resolveSlots(input: {
    readonly paths: ReadonlySet<string>
    readonly claims: readonly HostSlotClaim[]
}): HostResolvedSlots

export const Keymap: {
    Provider(props: { config: ResolvedConfig; children?: JSX.Element }): JSX.Element
    use(): HostKeymap
    useShortcuts(): HostShortcuts
    useState(): HostKeymapState
}

export type { Context, PanelInput, SlotMap, SlotPath }
