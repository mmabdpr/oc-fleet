// Owned browser-side Psychoscript host adapter. The fixture server composes
// the packaged plugin/gui modules as CommonJS factories and passes them here;
// this adapter keeps synchronous require/cache semantics, renders @opencode/ui
// nodes to DOM, and exposes host services backed by the deterministic RPC port.

/**
 * @typedef {{
 *   key?: string;
 *   role?: string;
 *   w?: string | number;
 *   pad?: number;
 *   gap?: number;
 *   wrap?: boolean;
 *   disabled?: boolean;
 *   minW?: number;
 *   minH?: number;
 *   shrink?: boolean;
 *   grow?: number;
 *   h?: string | number;
 *   border?: boolean;
 *   radius?: number;
 *   clip?: boolean;
 *   scrollY?: boolean;
 *   scrollX?: boolean;
 *   focusable?: boolean;
 *   align?: string;
 *   size?: string | number;
 *   lineHeight?: number;
 *   weight?: string | number;
 *   color?: string;
 *   textAlign?: string;
 *   variant?: string;
 *   pressed?: boolean;
 *   loading?: boolean;
 *   text?: string;
 *   onPress?: () => unknown;
 * }} UiProps
 */
/**
 * @typedef {{ exports: unknown }} FixtureModule
 * @typedef {(
 *   require: (specifier: string) => unknown,
 *   module: FixtureModule,
 *   exports: unknown,
 *   task: TaskApi,
 * ) => void} FixtureModuleFactory
 * @typedef {{
 *   spawn(callback: () => unknown): { cancel(): void };
 *   delay(seconds: number, callback: () => void): { cancel(): void };
 *   cancel(handle: unknown): void;
 * }} TaskApi
 * @typedef {{ sessionId: string }} SessionTab
 * @typedef {{ id: string; directory: string }} RoutedSession
 * @typedef {{ title?: string; placeholder?: string; value: string; resolve: (value: string | null) => void }} PromptState
 * @typedef {{ title?: string; body?: string; confirmLabel?: string; resolve: (value: boolean) => void }} ConfirmState
 * @typedef {{ title?: string; body?: string; resolve: () => void }} AlertState
 * @typedef {{ label: string; value: unknown }} SelectOption
 * @typedef {{ title?: string; options: SelectOption[]; value?: unknown; resolve: (value: unknown) => void }} SelectState
 * @typedef {{ title?: string; body?: string; variant?: string; icon?: string }} ToastState
 * @typedef {{ id: string; data: Record<string, unknown> }} DialogState
 * @typedef {{ seconds: number; active: boolean }} DelayRecord
 * @typedef {{
 *   panelOpen: boolean;
 *   panelPlacement: string;
 *   panelSessionId: string;
 *   panelDirectory: string;
 *   dialog: DialogState | null;
 *   select: SelectState | null;
 *   prompt: PromptState | null;
 *   confirm: ConfirmState | null;
 *   alert: AlertState | null;
 *   toast: ToastState | null | undefined;
 *   narrow: boolean;
 *   tabs: SessionTab[];
 *   routedSession: RoutedSession | null;
 *   routedChanged: unknown;
 * }} FleetState
 * @typedef {{
 *   sessionId: string;
 *   directory: string;
 *   active: boolean;
 *   placement: string;
 *   width: number;
 *   height: number;
 * }} PanelProps
 * @typedef {{ id?: string; render(view: unknown, props: unknown): unknown; onFocus?(props: PanelProps): void }} PanelSpec
 * @typedef {{ id: string; render(view: unknown, props: { data: Record<string, unknown> }): unknown; onDismiss?(): void }} DialogSpec
 * @typedef {{ id: string; title: string; run(): unknown }} CommandSpec
 * @typedef {{ paused: boolean; running: boolean; ticks: number; session?: string; parent?: string }} LoopReply
 * @typedef {{ ok: boolean; status: number; json: unknown; text: string; error: string }} RpcResult
 * @typedef {{
 *   mode: string;
 *   routedDirectory: string;
 *   panelWidth: number;
 *   panelHeight: number;
 *   promptAnswer: string;
 *   placementParam: string;
 *   fixtureState: string;
 *   loopMode: string;
 *   brokenLayout: boolean;
 *   stackedLayout: boolean;
 *   detailMode: string;
 *   legacyDesign: boolean;
 * }} FixtureConfig
 * @typedef {{
 *   ready: boolean;
 *   error: string;
 *   state?: FleetState;
 *   commands?: string[];
 *   panelId?: string | null;
 *   dialogId?: string;
 *   dialog?: DialogService;
 *   layout?: LayoutService;
 *   toast?: ToastService;
 *   version?: () => number;
 *   dismissDialog?: () => string | null;
 *   dispose?: (reason?: string) => void;
 * }} FleetHostHandle
 * @typedef {{
 *   TogglePanel(id: string): void;
 *   OpenPanel(id: string, opts?: unknown): void;
 *   Narrow(): boolean;
 * }} LayoutService
 * @typedef {{ Show(options?: unknown): void }} ToastService
 * @typedef {{
 *   Open(id: string, data?: Record<string, unknown>): void;
 *   Close(): void;
 *   PromptAsync(options?: unknown): Promise<string | null>;
 *   ConfirmAsync(options?: unknown): Promise<boolean>;
 *   AlertAsync(options?: unknown): Promise<void>;
 *   SelectAsync(options?: unknown): Promise<unknown>;
 * }} DialogService
 * @typedef {{
 *   Server: { RpcAsync(rpcId: string, method: string, input: unknown, options?: unknown): Promise<unknown> };
 *   Layout: LayoutService;
 *   Sessions: { Routed(): RoutedSession | null; RoutedChanged: { Connect(listener: unknown): { Disconnect(): void } } };
 *   Tabs: { List(): SessionTab[]; Open(opts?: unknown): void };
 *   Dialog: DialogService;
 *   Toast: ToastService;
 * }} Services
 * @typedef {{
 *   Handler(callback: unknown): unknown;
 *   Memo(name: unknown, version: unknown, render: () => unknown): unknown;
 * }} FixtureView
 * @typedef {{
 *   text(content: unknown, props?: unknown): HTMLElement;
 *   row(props?: unknown, children?: unknown): HTMLElement;
 *   col(props?: unknown, children?: unknown): HTMLElement;
 *   button(props?: unknown): HTMLButtonElement;
 * }} FixtureUi
 * @typedef {{
 *   CreateSignal(): { Version(): number; Fire(): void; Connect(): { Disconnect(): void } };
 *   Disposing: { Connect(listener: (reason: string) => void): { Disconnect(): void } };
 *   GetService(name: string): unknown;
 *   AddCommand(spec: CommandSpec): Record<string, never>;
 *   AddPanel(spec: PanelSpec): Record<string, never>;
 *   AddDialog(spec: DialogSpec): Record<string, never>;
 * }} FixtureContext
 */

/** @typedef {{ entry: string; contract: string }} FixtureManifest */

const supportedFixtureModes = new Set(["side", "popup", "no-session", "no-shell-tab", "error"])
const supportedToastVariants = new Set(["default", "success", "error", "loading"])

/**
 * @param {unknown} variant
 * @returns {boolean}
 */
function isSupportedToastVariant(variant) {
    return variant === undefined || (typeof variant === "string" && supportedToastVariants.has(variant))
}

/** @type {typeof globalThis & { __fleetHost?: FleetHostHandle; __fleetMissingReady?: boolean; bootFixtureHost?: (factoryTable: Record<string, FixtureModuleFactory>, manifest: unknown) => void }} */
const globalScope =
    /** @type {typeof globalThis & { __fleetHost?: FleetHostHandle; __fleetMissingReady?: boolean; bootFixtureHost?: (factoryTable: Record<string, FixtureModuleFactory>, manifest: unknown) => void }} */ (
        globalThis
    )

/**
 * @param {unknown} value
 * @returns {value is Record<string, unknown>}
 */
function isRecord(value) {
    return typeof value === "object" && value !== null
}

/**
 * @param {unknown} value
 * @returns {value is { setup(ctx: unknown): unknown }}
 */
function isSetupModule(value) {
    return isRecord(value) && typeof value.setup === "function"
}

/**
 * @param {unknown} value
 * @returns {value is { catch(handler: (reason: unknown) => void): unknown }}
 */
function isCatchable(value) {
    return isRecord(value) && typeof value.catch === "function"
}

/**
 * @param {unknown} value
 * @returns {value is { cancel(): void }}
 */
function isCancelable(value) {
    return isRecord(value) && typeof value.cancel === "function"
}

/**
 * @param {unknown} value
 * @returns {string}
 */
function errorText(value) {
    if (isRecord(value) && value.stack) return String(value.stack)
    return String(value)
}

/**
 * @param {unknown} value
 * @returns {string}
 */
function errorMessage(value) {
    if (isRecord(value) && value.message) return String(value.message)
    return String(value)
}

/**
 * @param {unknown} value
 * @returns {unknown}
 */
function errorStack(value) {
    if (isRecord(value) && value.stack) return value.stack
    return value
}

/**
 * @param {unknown} value
 * @returns {UiProps}
 */
function normalizeProps(value) {
    if (!isRecord(value)) return {}
    return /** @type {UiProps} */ (/** @type {unknown} */ (value))
}

/**
 * @param {unknown} options
 * @param {string} key
 * @returns {string | undefined}
 */
function optionString(options, key) {
    if (!isRecord(options)) return undefined
    const value = options[key]
    return typeof value === "string" ? value : undefined
}

/**
 * @param {unknown} options
 * @param {string} key
 * @returns {unknown}
 */
function optionValue(options, key) {
    if (!isRecord(options)) return undefined
    return options[key]
}

/**
 * @param {unknown} options
 * @returns {SelectOption[]}
 */
function selectOptions(options) {
    if (!isRecord(options) || !Array.isArray(options.options)) return []
    /** @type {SelectOption[]} */
    const narrowed = []
    for (const option of options.options) {
        if (isRecord(option) && typeof option.label === "string") {
            narrowed.push({ label: option.label, value: option.value })
        }
    }
    return narrowed
}

/**
 * @param {URLSearchParams} params
 * @returns {FixtureConfig}
 */
function parseFixtureConfig(params) {
    const mode = params.get("mode") || "side"
    if (!supportedFixtureModes.has(mode)) throw new Error(`unsupported fixture mode: ${mode}`)
    const width = Number(params.get("width"))
    const height = Number(params.get("height"))
    const layoutMode = params.get("layout") || ""
    return {
        mode,
        routedDirectory: params.get("directory") || "/workspace",
        panelWidth: width > 0 ? width : 623,
        panelHeight: height > 0 ? height : 800,
        promptAnswer: params.get("prompt") || "",
        placementParam: params.get("placement") === "mobile" ? "mobile" : "side",
        fixtureState: params.get("state") || "populated",
        loopMode: params.get("loop") || "",
        brokenLayout: layoutMode === "broken",
        stackedLayout: layoutMode === "stacked",
        detailMode: params.get("detail") === "inline" ? "inline" : "overlay",
        legacyDesign: params.get("design") === "legacy",
    }
}

/**
 * @param {FixtureConfig} config
 * @returns {FleetState}
 */
function createFixtureState(config) {
    const tabbedLayout = config.mode === "side" || config.mode === "error" || config.mode === "no-session"
    return {
        panelOpen: false,
        panelPlacement: config.placementParam,
        panelSessionId: "",
        panelDirectory: config.routedDirectory,
        dialog: null,
        select: null,
        prompt: null,
        confirm: null,
        alert: null,
        toast: null,
        narrow: config.mode === "popup",
        tabs: tabbedLayout ? [{ sessionId: "ses_main" }] : [],
        routedSession: config.mode === "no-session" ? null : { id: "ses_main", directory: config.routedDirectory },
        routedChanged: null,
    }
}

/**
 * @param {unknown} err
 * @returns {void}
 */
function handleBootFailure(err) {
    const root = document.getElementById("host")
    if (root) root.textContent = `host boot failed: ${errorMessage(err)}`
    if (globalScope.__fleetHost) {
        globalScope.__fleetHost.ready = false
        globalScope.__fleetHost.error = String(errorStack(err))
    }
}

/**
 * @param {unknown} value
 * @returns {FixtureManifest | undefined}
 */
function narrowManifest(value) {
    if (!isRecord(value)) return undefined
    if (typeof value.entry !== "string" || value.entry.length === 0) return undefined
    if (typeof value.contract !== "string" || value.contract.length === 0) return undefined
    return { entry: value.entry, contract: value.contract }
}

/**
 * @param {Record<string, FixtureModuleFactory>} factoryTable
 * @param {unknown} manifest
 * @returns {void}
 */
function bootFixtureHost(factoryTable, manifest) {
    const boot = async () => {
        globalScope.__fleetHost = { ready: false, error: "" }
        const fixtureManifest = narrowManifest(manifest)
        if (fixtureManifest === undefined) throw new Error("fixture host manifest must declare entry and contract")
        /**
         * @param {unknown} err
         * @returns {void}
         */
        function recordError(err) {
            const text = errorText(err)
            if (globalScope.__fleetHost) globalScope.__fleetHost.error = text
            console.error(err)
        }
        globalScope.addEventListener("error", (event) => {
            const errorEvent = /** @type {ErrorEvent} */ (event)
            recordError(/** @type {unknown} */ (errorEvent.error) || errorEvent.message)
        })
        globalScope.addEventListener("unhandledrejection", (event) => {
            const rejectionEvent = /** @type {PromiseRejectionEvent} */ (event)
            recordError(/** @type {unknown} */ (rejectionEvent.reason))
        })
        const params = new URLSearchParams(globalScope.location.search)
        const config = parseFixtureConfig(params)
        const {
            mode,
            routedDirectory,
            panelWidth,
            panelHeight,
            promptAnswer,
            placementParam,
            fixtureState,
            loopMode,
            brokenLayout,
            stackedLayout,
            detailMode,
            legacyDesign,
        } = config
        const root = document.getElementById("host")
        if (!root) throw new Error("fixture host element #host is missing")
        const hostRoot = root
        const state = createFixtureState(config)
        let version = 0
        /** @type {PanelSpec | null} */
        let panelSpec = null
        /** @type {Map<string, DialogSpec>} */
        const dialogSpecs = new Map()
        /** @type {CommandSpec[]} */
        const commands = []
        /** @type {((reason: string) => void)[]} */
        const disposingListeners = []
        /** @type {DelayRecord[]} */
        const scheduledDelays = []
        /** @type {Map<string, FixtureModuleFactory>} */
        const factories = new Map(Object.entries(factoryTable))

        // Report only timers that are still scheduled. Completed request deadlines
        // clear themselves, so the panel keeps exactly its recurring background
        // delay instead of leaking one deadline per RPC call.
        const activeDelays = () =>
            scheduledDelays
                .filter((record) => record.active)
                .map((record) => record.seconds)
                .join(",")

        function fixtureLoopReply() {
            if (loopMode === "orchestrator-open") {
                return { paused: false, running: true, ticks: 0, session: "ses_loop", parent: "ses_orchestrator" }
            }
            if (loopMode === "orchestrator-return") {
                return { paused: false, running: true, ticks: 0, session: "ses_main", parent: "ses_orchestrator" }
            }
            return { paused: false, running: false, ticks: 0 }
        }

        /**
         * @param {HTMLElement} el
         * @param {UiProps} props
         * @returns {void}
         */
        function applyLayoutProps(el, props) {
            if (props.w !== undefined) el.dataset.w = String(props.w)
            if (props.pad !== undefined) el.dataset.pad = String(props.pad)
            if (props.gap !== undefined) el.dataset.gap = String(props.gap)
            if (props.wrap !== undefined) el.dataset.wrap = String(props.wrap)
            if (props.disabled !== undefined) el.dataset.disabled = String(Boolean(props.disabled))
        }

        /** @type {Record<string, string>} */
        const LINE_HEIGHTS = {
            12: "18px",
            14: "20px",
            16: "24px",
            20: "24px",
            25: "30px",
            31: "36px",
        }

        /** @type {Record<string, string>} */
        const TOKEN_COLORS = {
            "surface-canvas": "#080d16",
            "surface-panel": "#10161f",
            "surface-raised": "#19202a",
            "surface-hover": "#212935",
            "surface-inset": "#04070e",
            "border-subtle": "#353e4a",
            "border-control": "#708298",
            "border-strong": "#92a7bd",
            "border-weak": "#353e4a",
            "text-base": "#eaeff5",
            "text-weak": "#b5bfcb",
            "text-muted": "#94a0ae",
            "text-inverse": "#fcfcfc",
            accent: "#0061d8",
            "accent-hover": "#0053c2",
            "accent-soft": "#1a2e4c",
            "focus-ring": "#6abfff",
            "status-info": "#6fc8ff",
            "status-success": "#7cdd93",
            "status-danger": "#ff8d8f",
            "status-warn": "#fac547",
            "status-neutral": "#b5bfcb",
            "status-info-bg": "#0e2c3f",
            "status-success-bg": "#15301b",
            "status-danger-bg": "#421b1c",
            "status-warn-bg": "#342707",
            scrim: "#010204",
        }

        /**
         * @param {unknown} value
         * @returns {string | undefined}
         */
        function styleWidth(value) {
            if (value === "full") return "100%"
            if (typeof value === "number" && Number.isFinite(value)) return `${value}px`
            if (typeof value === "string" && /^\d+(?:\.\d+)?%$/.test(value)) return value
            return undefined
        }

        /**
         * @param {string | undefined} color
         * @returns {string}
         */
        function textColor(color) {
            if (typeof color !== "string") return TOKEN_COLORS["text-base"]
            return TOKEN_COLORS[color] || color || TOKEN_COLORS["text-base"]
        }

        /**
         * @param {string} align
         * @returns {string}
         */
        function alignValue(align) {
            if (align === "center") return "center"
            if (align === "start") return "flex-start"
            if (align === "end") return "flex-end"
            return align
        }

        /**
         * @param {CSSStyleDeclaration} style
         * @param {UiProps} p
         * @returns {void}
         */
        function applyBoxLayout(style, p) {
            style.boxSizing = "border-box"
            style.minWidth = typeof p.minW === "number" ? `${p.minW}px` : "auto"
            if (typeof p.minH === "number") style.minHeight = `${p.minH}px`
            style.flexShrink = p.shrink ? "1" : "0"
            const width = styleWidth(p.w)
            if (width !== undefined) style.width = width
            if (typeof p.grow === "number") style.flexGrow = String(p.grow)
            if (p.h === "full") style.height = "100%"
            else if (typeof p.h === "number" && Number.isFinite(p.h)) style.height = `${p.h}px`
        }

        /**
         * @param {HTMLElement} el
         * @param {CSSStyleDeclaration} style
         * @param {UiProps} p
         * @param {string} kind
         * @returns {void}
         */
        function applyContainerLayout(el, style, p, kind) {
            style.display = "flex"
            style.flexDirection = kind === "row" ? "row" : "column"
            if (typeof p.gap === "number") style.gap = `${p.gap}px`
            if (typeof p.pad === "number") style.padding = `${p.pad}px`
            if (p.border) {
                const borderColor =
                    typeof p.border === "string"
                        ? TOKEN_COLORS[p.border] || TOKEN_COLORS["border-subtle"]
                        : TOKEN_COLORS["border-subtle"]
                style.border = `1px solid ${borderColor}`
            }
            if (typeof p.radius === "number") style.borderRadius = `${p.radius}px`
            if (p.clip) style.overflow = "hidden"
            if (p.scrollY) style.overflowY = "auto"
            if (p.focusable) el.tabIndex = 0
            if (p.scrollX) style.overflowX = "auto"
            if (p.wrap) style.flexWrap = "wrap"
            if (typeof p.align === "string") style.alignItems = alignValue(p.align)
        }

        /**
         * @param {CSSStyleDeclaration} style
         * @param {UiProps} p
         * @returns {void}
         */
        function applyTextLayout(style, p) {
            style.whiteSpace = p.wrap ? "normal" : "nowrap"
            style.overflowWrap = p.wrap ? "anywhere" : "normal"
            const size = typeof p.size === "number" ? p.size : 12
            style.fontSize = `${size}px`
            const lineHeight =
                typeof p.lineHeight === "number" ? p.lineHeight : (LINE_HEIGHTS[String(size)] ?? LINE_HEIGHTS["12"])
            style.lineHeight = typeof lineHeight === "number" ? `${lineHeight}px` : lineHeight
            style.fontWeight = p.weight ? String(p.weight) : "400"
            style.color = textColor(p.color)
            if (typeof p.textAlign === "string") style.textAlign = p.textAlign
        }

        /**
         * @param {CSSStyleDeclaration} style
         * @param {UiProps} p
         * @returns {void}
         */
        function applyButtonLayout(style, p) {
            style.fontSize = "12px"
            style.lineHeight = "18px"
            style.fontWeight = "600"
            style.padding = "8px 4px"
            style.minHeight = typeof p.minH === "number" ? `${p.minH}px` : "40px"
            style.border = `1px solid ${TOKEN_COLORS["border-control"]}`
            style.borderRadius = "8px"
            style.background =
                p.variant === "ghost"
                    ? "transparent"
                    : p.variant === "contrast"
                      ? TOKEN_COLORS.accent
                      : TOKEN_COLORS["surface-raised"]
            style.color = p.variant === "contrast" ? TOKEN_COLORS["text-inverse"] : TOKEN_COLORS["text-base"]
            style.fontFamily = "inherit"
            style.cursor = p.disabled ? "not-allowed" : "pointer"
            if (p.pressed) style.background = TOKEN_COLORS["accent-soft"]
            if (p.disabled) {
                style.background = TOKEN_COLORS["surface-inset"]
                style.borderColor = TOKEN_COLORS["border-subtle"]
                style.color = TOKEN_COLORS["text-muted"]
                style.opacity = "0.55"
            }
            if (p.loading) {
                style.borderColor = TOKEN_COLORS["border-control"]
                style.color = TOKEN_COLORS["text-weak"]
                style.opacity = "0.65"
            }
        }

        /**
         * @param {HTMLElement} el
         * @param {UiProps} props
         * @param {string} kind
         * @returns {void}
         */
        function applyLayout(el, props, kind) {
            const p = props
            const style = el.style
            applyBoxLayout(style, p)
            if (kind === "row" || kind === "col") applyContainerLayout(el, style, p, kind)
            else if (kind === "text") applyTextLayout(style, p)
            else if (kind === "button") applyButtonLayout(style, p)
        }

        /**
         * @param {HTMLElement} el
         * @param {unknown} value
         * @returns {void}
         */
        function appendNode(el, value) {
            el.appendChild(/** @type {Node} */ (value))
        }

        /**
         * @param {HTMLElement} el
         * @param {unknown} children
         * @returns {void}
         */
        function appendChildren(el, children) {
            if (!Array.isArray(children)) return
            for (const child of children) {
                if (child === null || child === undefined || child === false) continue
                if (Array.isArray(child)) {
                    for (const nested of child) {
                        if (nested) appendNode(el, nested)
                    }
                } else if (typeof child === "string") {
                    el.appendChild(document.createTextNode(child))
                } else {
                    appendNode(el, child)
                }
            }
        }

        /**
         * @param {HTMLElement} el
         * @param {UiProps} props
         * @returns {void}
         */
        function bindPressHandler(el, props) {
            if (typeof props.onPress !== "function") return
            const onPress = props.onPress
            el.onclick = (event) => {
                event.stopPropagation()
                try {
                    const result = onPress()
                    if (isCatchable(result)) result.catch(recordError)
                } catch (err) {
                    recordError(err)
                }
            }
        }

        /**
         * @template {keyof HTMLElementTagNameMap} T
         * @param {T} tag
         * @param {unknown} props
         * @param {unknown} children
         * @param {string} kind
         * @returns {HTMLElementTagNameMap[T]}
         */
        function makeNode(tag, props, children, kind) {
            const p = normalizeProps(props)
            const el = document.createElement(tag)
            if (p.key) el.dataset.key = p.key
            if (p.role) el.dataset.role = p.role
            applyLayoutProps(el, p)
            applyLayout(el, p, kind)
            appendChildren(el, children)
            bindPressHandler(el, p)
            return el
        }

        // Patch keyed nodes in place across renders so refreshes keep the same
        // control attached between a pointer press and release.
        /**
         * @param {Node} current
         * @param {Node} next
         * @returns {boolean}
         */
        function sameNodeShape(current, next) {
            if (current.nodeType !== next.nodeType) return false
            if (current.nodeType !== 1) return true
            const currentElement = /** @type {HTMLElement} */ (current)
            const nextElement = /** @type {HTMLElement} */ (next)
            if (currentElement.tagName !== nextElement.tagName) return false
            const currentKey = currentElement.dataset.key
            const nextKey = nextElement.dataset.key
            if (currentKey !== undefined || nextKey !== undefined) return currentKey === nextKey
            return true
        }

        /**
         * @param {HTMLElement} current
         * @param {HTMLElement} next
         * @returns {void}
         */
        function syncElementAttributes(current, next) {
            for (const attribute of Array.from(current.attributes)) {
                if (!next.hasAttribute(attribute.name)) current.removeAttribute(attribute.name)
            }
            for (const attribute of Array.from(next.attributes)) {
                if (attribute.name === "style") continue
                if (current.getAttribute(attribute.name) !== attribute.value) {
                    current.setAttribute(attribute.name, attribute.value)
                }
            }
            current.style.cssText = next.style.cssText
            current.onclick = next.onclick || null
            current.oninput = next.oninput || null
            if (current.tagName === "INPUT" && "value" in next) {
                const currentInput = /** @type {HTMLInputElement} */ (current)
                const nextInput = /** @type {HTMLInputElement} */ (next)
                if (currentInput.value !== nextInput.value) currentInput.value = nextInput.value
            }
        }

        /**
         * @param {Node} current
         * @param {Node} next
         * @returns {Node}
         */
        function patchNode(current, next) {
            if (current.nodeType === 3) {
                if (current.nodeValue !== next.nodeValue) current.nodeValue = next.nodeValue
                return current
            }
            if (current.nodeType !== 1 || next.nodeType !== 1) return next
            const currentElement = /** @type {HTMLElement} */ (current)
            const nextElement = /** @type {HTMLElement} */ (next)
            if (currentElement.tagName !== nextElement.tagName) return next
            syncElementAttributes(currentElement, nextElement)
            patchChildren(currentElement, nextElement)
            return current
        }

        /**
         * @param {HTMLElement} currentParent
         * @param {HTMLElement} nextParent
         * @returns {void}
         */
        function patchChildren(currentParent, nextParent) {
            const currentChildren = Array.from(currentParent.childNodes)
            const nextChildren = Array.from(nextParent.childNodes)
            /** @type {Map<string, HTMLElement>} */
            const keyed = new Map()
            for (const child of currentChildren) {
                if (child.nodeType !== 1) continue
                const element = /** @type {HTMLElement} */ (child)
                if (element.dataset.key !== undefined && !keyed.has(element.dataset.key)) {
                    keyed.set(element.dataset.key, element)
                }
            }
            const used = new Set()
            let unkeyedIndex = 0
            const resolved = nextChildren.map((nextChild) => {
                const nextKey =
                    nextChild.nodeType === 1 ? /** @type {HTMLElement} */ (nextChild).dataset.key : undefined
                /** @type {Node | undefined} */
                let candidate
                if (nextKey !== undefined) {
                    candidate = keyed.get(nextKey)
                } else {
                    while (unkeyedIndex < currentChildren.length) {
                        const child = currentChildren[unkeyedIndex]
                        unkeyedIndex += 1
                        if (used.has(child)) continue
                        if (child.nodeType === 1 && /** @type {HTMLElement} */ (child).dataset.key !== undefined)
                            continue
                        if (sameNodeShape(child, nextChild)) {
                            candidate = child
                            break
                        }
                    }
                }
                if (candidate && !used.has(candidate) && sameNodeShape(candidate, nextChild)) {
                    used.add(candidate)
                    return patchNode(candidate, nextChild)
                }
                return nextChild
            })
            for (const child of currentChildren) {
                if (!used.has(child)) child.remove()
            }
            for (let index = 0; index < resolved.length; index += 1) {
                const existing = currentParent.childNodes[index]
                if (existing !== resolved[index]) {
                    currentParent.insertBefore(resolved[index], existing || null)
                }
            }
        }

        /** @type {FixtureUi} */
        const ui = {
            text(content, props) {
                return makeNode("span", { ...normalizeProps(props), role: "text" }, [String(content ?? "")], "text")
            },
            row(props, children) {
                return makeNode("div", { ...normalizeProps(props), role: "row" }, children, "row")
            },
            col(props, children) {
                return makeNode("div", { ...normalizeProps(props), role: "col" }, children, "col")
            },
            button(props) {
                const p = normalizeProps(props)
                const el = makeNode("button", { ...p, role: "button" }, [String(p.text ? p.text : "")], "button")
                el.type = "button"
                if (p.disabled) el.disabled = true
                if (p.pressed !== undefined) el.setAttribute("aria-pressed", String(p.pressed))
                return el
            },
        }

        /** @type {FixtureView} */
        const view = {
            Handler(callback) {
                return callback
            },
            Memo(_name, _version, render) {
                return render()
            },
        }

        const pluginModule = {
            contract: fixtureManifest.contract,
            /**
             * @param {unknown} setup
             * @returns {{ setup: unknown }}
             */
            defineWindow(setup) {
                return { setup }
            },
        }

        /** @type {TaskApi} */
        const task = {
            spawn(callback) {
                Promise.resolve()
                    .then(callback)
                    .catch((err) => {
                        recordError(err)
                    })
                return {
                    cancel() {
                        return undefined
                    },
                }
            },
            delay(seconds, callback) {
                const record = { seconds, active: true }
                scheduledDelays.push(record)
                let cancelled = false
                const id = globalScope.setTimeout(() => {
                    record.active = false
                    if (!cancelled) callback()
                }, seconds * 1000)
                return {
                    cancel() {
                        cancelled = true
                        record.active = false
                        globalScope.clearTimeout(id)
                    },
                }
            },
            cancel(handle) {
                if (isCancelable(handle)) handle.cancel()
            },
        }

        /** @type {Map<string, FixtureModule>} */
        const cache = new Map()
        /**
         * @param {string} name
         * @returns {unknown}
         */
        function load(name) {
            const file = name.endsWith(".js") ? name : `${name}.js`
            const cached = cache.get(file)
            if (cached) return cached.exports
            const factory = factories.get(file)
            if (factory === undefined) throw new Error(`missing plugin module ${file}`)
            /** @type {FixtureModule} */
            const module = { exports: {} }
            cache.set(file, module)
            /**
             * @param {string} specifier
             * @returns {unknown}
             */
            const localRequire = (specifier) => {
                if (specifier === "@opencode/plugin") return pluginModule
                if (specifier === "@opencode/ui") return ui
                if (specifier.startsWith("./")) return load(specifier.slice(2))
                throw new Error(`unexpected require(${specifier})`)
            }
            factory(localRequire, module, module.exports, task)
            return module.exports
        }

        function panelProps() {
            return {
                sessionId: state.panelSessionId,
                directory: state.panelDirectory,
                active: true,
                placement: state.panelPlacement,
                width: panelWidth,
                height: panelHeight,
            }
        }

        /**
         * @param {string} placement
         * @param {string | undefined} sessionId
         * @returns {void}
         */
        function openPanel(placement, sessionId) {
            state.panelOpen = true
            state.panelPlacement = placementParam === "mobile" ? "mobile" : placement || "side"
            const routed = state.routedSession
            state.panelSessionId = sessionId || (routed && routed.id) || "ses_main"
            state.panelDirectory = (routed && routed.directory) || "/workspace"
            if (panelSpec && typeof panelSpec.onFocus === "function") panelSpec.onFocus(panelProps())
            render()
        }

        function closePanel() {
            state.panelOpen = false
            render()
        }

        /**
         * @param {FleetState} currentState
         * @param {Map<string, DialogSpec>} specs
         * @returns {DialogSpec | null}
         */
        function resolveDialogSpec(currentState, specs) {
            if (!currentState.dialog) return null
            return specs.get(currentState.dialog.id) ?? null
        }

        /**
         * @param {FleetState} currentState
         * @param {DialogSpec | null} dialogSpec
         * @returns {boolean}
         */
        function isInlineTaskDetail(currentState, dialogSpec) {
            return (
                detailMode === "inline" &&
                currentState.dialog !== null &&
                currentState.dialog.id === "task" &&
                dialogSpec !== null
            )
        }

        function renderCommandPalette() {
            const palette = document.createElement("div")
            palette.dataset.key = "host-commands"
            for (const command of commands) {
                const button = document.createElement("button")
                button.type = "button"
                button.dataset.key = `host-command-${command.id}`
                button.dataset.role = "button"
                button.textContent = command.title
                button.onclick = (event) => {
                    event.stopPropagation()
                    try {
                        const result = command.run()
                        if (isCatchable(result)) result.catch(recordError)
                    } catch (err) {
                        recordError(err)
                    }
                }
                palette.appendChild(button)
            }
            return palette
        }

        /**
         * @param {HTMLElement} shell
         * @param {DialogSpec | null} dialogSpec
         * @param {boolean} inlineTaskDetail
         * @returns {void}
         */
        function appendPanel(shell, dialogSpec, inlineTaskDetail) {
            if (!state.panelOpen || !panelSpec) return
            const hostPanel = document.createElement("div")
            hostPanel.dataset.key = "host-panel"
            hostPanel.dataset.placement = state.panelPlacement
            hostPanel.dataset.width = String(panelWidth)
            hostPanel.style.width = `${panelWidth}px`
            hostPanel.style.boxSizing = "border-box"
            hostPanel.style.padding = "0"
            hostPanel.style.border = "0"
            const node = panelSpec.render(view, panelProps())
            if (node) hostPanel.appendChild(/** @type {Node} */ (node))
            if (inlineTaskDetail && dialogSpec && state.dialog) {
                const inlineDetail = dialogSpec.render(view, { data: state.dialog.data || {} })
                if (inlineDetail) hostPanel.appendChild(/** @type {Node} */ (inlineDetail))
            }
            hostPanel.dataset.delays = activeDelays()
            shell.appendChild(hostPanel)
        }

        /**
         * @param {HTMLElement} shell
         * @param {DialogSpec} dialogSpec
         * @param {FleetState} currentState
         * @returns {void}
         */
        function appendDialog(shell, dialogSpec, currentState) {
            const dialog = currentState.dialog
            if (!dialog) return
            if (dialog.id === "task" || dialog.id === "text") {
                const overlay = document.createElement("div")
                overlay.dataset.key = `host-dialog-${dialog.id}`
                overlay.dataset.role = "dialog"
                overlay.style.position = "fixed"
                overlay.style.inset = "0"
                overlay.style.display = "flex"
                overlay.style.alignItems = "center"
                overlay.style.justifyContent = "center"
                overlay.style.padding = "24px"
                overlay.style.background = "rgba(1, 2, 4, 0.72)"
                overlay.style.zIndex = "15"
                const frame = document.createElement("div")
                frame.dataset.key = `host-dialog-${dialog.id}-frame`
                frame.style.width = "820px"
                frame.style.maxWidth = "92vw"
                // Host large dialogs are a fixed-height frame that neither scrolls nor
                // grows: a page must scroll itself or its content is clipped.
                frame.style.height = "86vh"
                frame.style.display = "flex"
                frame.style.flexDirection = "column"
                frame.style.overflow = "hidden"
                frame.style.background = TOKEN_COLORS["surface-panel"]
                frame.style.border = `1px solid ${TOKEN_COLORS["border-subtle"]}`
                frame.style.borderRadius = "12px"
                frame.style.padding = "16px"
                frame.style.boxSizing = "border-box"
                const node = dialogSpec.render(view, { data: dialog.data || {} })
                if (node) frame.appendChild(/** @type {Node} */ (node))
                frame.dataset.delays = activeDelays()
                overlay.appendChild(frame)
                shell.appendChild(overlay)
                return
            }
            const hostDialog = document.createElement("div")
            hostDialog.dataset.key = `host-dialog-${dialog.id}`
            hostDialog.style.width = `${panelWidth}px`
            hostDialog.style.boxSizing = "border-box"
            hostDialog.style.padding = "0"
            hostDialog.style.border = "0"
            if (params.get("dialogFrame") === "fixed") {
                // Host large dialogs are a fixed-height frame that neither scrolls nor grows.
                hostDialog.style.height = "86vh"
                hostDialog.style.display = "flex"
                hostDialog.style.flexDirection = "column"
                hostDialog.style.overflow = "hidden"
            }
            const node = dialogSpec.render(view, { data: dialog.data || {} })
            if (node) hostDialog.appendChild(/** @type {Node} */ (node))
            hostDialog.dataset.delays = activeDelays()
            shell.appendChild(hostDialog)
        }

        /**
         * @param {HTMLElement} shell
         * @returns {void}
         */
        function appendToast(shell) {
            const current = state.toast
            if (!current) return
            const toast = document.createElement("div")
            toast.dataset.key = "host-toast"
            toast.dataset.role = "status"
            toast.dataset.variant = current.variant || ""
            toast.dataset.icon = current.icon || ""
            const title = current.title || ""
            const body = current.body || ""
            toast.textContent = body ? `${title} ${body}` : title
            shell.appendChild(toast)
        }

        /**
         * @param {HTMLElement} shell
         * @returns {void}
         */
        function appendSelect(shell) {
            const current = state.select
            if (!current) return
            const modal = document.createElement("div")
            modal.dataset.key = "host-select-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-select-title"
            title.textContent = current.title || ""
            modal.appendChild(title)
            current.options.forEach((option, index) => {
                const button = document.createElement("button")
                button.type = "button"
                button.dataset.key = `host-select-option-${index}`
                button.dataset.value = String(option.value)
                button.textContent = option.label
                button.onclick = (event) => {
                    event.stopPropagation()
                    const active = state.select
                    state.select = null
                    if (active) active.resolve(option.value)
                    render()
                }
                modal.appendChild(button)
            })
            shell.appendChild(modal)
        }

        /**
         * @param {HTMLElement} shell
         * @returns {void}
         */
        function appendPrompt(shell) {
            const current = state.prompt
            if (!current) return
            const modal = document.createElement("div")
            modal.dataset.key = "host-prompt-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-prompt-title"
            title.textContent = current.title || ""
            modal.appendChild(title)
            const input = document.createElement("input")
            input.type = "text"
            input.dataset.key = "host-prompt-input"
            input.placeholder = current.placeholder || ""
            input.value = current.value || ""
            input.oninput = (event) => {
                const target = /** @type {HTMLInputElement | null} */ (event.currentTarget)
                if (state.prompt && target) state.prompt.value = target.value
            }
            modal.appendChild(input)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-prompt-confirm"
            confirm.textContent = "Confirm"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const active = state.prompt
                const target = /** @type {HTMLElement} */ (event.currentTarget)
                const dialog = target.closest('[data-key="host-prompt-dialog"]')
                const promptInput = dialog
                    ? /** @type {HTMLInputElement | null} */ (dialog.querySelector('[data-key="host-prompt-input"]'))
                    : null
                const value = promptInput ? promptInput.value : ""
                state.prompt = null
                if (active) active.resolve(value)
                render()
            }
            modal.appendChild(confirm)
            const cancel = document.createElement("button")
            cancel.type = "button"
            cancel.dataset.key = "host-prompt-cancel"
            cancel.textContent = "Cancel"
            cancel.onclick = (event) => {
                event.stopPropagation()
                const active = state.prompt
                state.prompt = null
                if (active) active.resolve(null)
                render()
            }
            modal.appendChild(cancel)
            shell.appendChild(modal)
        }

        /**
         * @param {HTMLElement} shell
         * @returns {void}
         */
        function appendConfirm(shell) {
            const current = state.confirm
            if (!current) return
            const modal = document.createElement("div")
            modal.dataset.key = "host-confirm-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-confirm-title"
            title.textContent = current.title || ""
            modal.appendChild(title)
            const body = document.createElement("div")
            body.dataset.key = "host-confirm-body"
            body.textContent = current.body || ""
            modal.appendChild(body)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-confirm-confirm"
            confirm.textContent = current.confirmLabel || "Confirm"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const active = state.confirm
                state.confirm = null
                if (active) active.resolve(true)
                render()
            }
            modal.appendChild(confirm)
            const cancel = document.createElement("button")
            cancel.type = "button"
            cancel.dataset.key = "host-confirm-cancel"
            cancel.textContent = "Cancel"
            cancel.onclick = (event) => {
                event.stopPropagation()
                const active = state.confirm
                state.confirm = null
                if (active) active.resolve(false)
                render()
            }
            modal.appendChild(cancel)
            shell.appendChild(modal)
        }

        /**
         * @param {HTMLElement} shell
         * @returns {void}
         */
        function appendAlert(shell) {
            const current = state.alert
            if (!current) return
            const modal = document.createElement("div")
            modal.dataset.key = "host-alert-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-alert-title"
            title.textContent = current.title || ""
            modal.appendChild(title)
            const body = document.createElement("div")
            body.dataset.key = "host-alert-body"
            body.textContent = current.body || ""
            modal.appendChild(body)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-alert-confirm"
            confirm.textContent = "OK"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const active = state.alert
                state.alert = null
                if (active) active.resolve()
                render()
            }
            modal.appendChild(confirm)
            shell.appendChild(modal)
        }

        /**
         * @param {HTMLElement} container
         * @returns {void}
         */
        function applyBrokenLayout(container) {
            const panel = /** @type {HTMLElement | null} */ (container.querySelector('[data-key="fleet-panel"]'))
            if (panel) panel.style.overflow = "visible"
            const columns = /** @type {HTMLElement | null} */ (container.querySelector('[data-key="fleet-columns"]'))
            if (columns) {
                columns.style.flexWrap = "nowrap"
                columns.style.overflow = "visible"
            }
            for (const element of container.querySelectorAll('[data-key^="fleet-column-"]')) {
                const el = /** @type {HTMLElement} */ (element)
                const key = el.dataset.key || ""
                if (/^fleet-column-[a-z]+$/.test(key)) {
                    el.style.width = "400px"
                    el.style.flexShrink = "0"
                }
            }
            for (const element of container.querySelectorAll('[data-key^="fleet-card-title-"]')) {
                const el = /** @type {HTMLElement} */ (element)
                el.style.whiteSpace = "nowrap"
                el.style.width = "500px"
            }
        }

        /**
         * @param {HTMLElement} container
         * @returns {void}
         */
        function applyStackedLayout(container) {
            const columns = /** @type {HTMLElement | null} */ (container.querySelector('[data-key="fleet-columns"]'))
            if (columns) {
                columns.style.width = "100%"
                columns.style.flexWrap = "wrap"
                columns.style.overflow = "visible"
            }
            for (const element of container.querySelectorAll('[data-key^="fleet-column-"]')) {
                const el = /** @type {HTMLElement} */ (element)
                const key = el.dataset.key || ""
                if (/^fleet-column-[a-z]+$/.test(key)) {
                    el.style.width = "48%"
                    el.style.minWidth = "0px"
                    el.style.flexShrink = "1"
                }
            }
        }

        /**
         * @param {HTMLElement} container
         * @returns {void}
         */
        function applyLegacyDesign(container) {
            for (const element of container.querySelectorAll('[data-key^="fleet-card-badge-"]')) {
                const el = /** @type {HTMLElement} */ (element)
                el.style.border = "0"
                el.style.padding = "0"
                el.style.borderRadius = "0"
            }
            const metaPrefixes = [
                '[data-key^="fleet-card-size-"]',
                '[data-key^="fleet-card-risk-"]',
                '[data-key^="fleet-card-priority-"]',
            ]
            for (const prefix of metaPrefixes) {
                for (const element of container.querySelectorAll(prefix)) {
                    const el = /** @type {HTMLElement} */ (element)
                    el.style.fontSize = "11px"
                }
            }
            for (const element of container.querySelectorAll('[data-key^="fleet-card-risk-"]')) {
                const el = /** @type {HTMLElement} */ (element)
                el.style.color = "#e6e6e6"
            }
        }

        function render() {
            const shell = document.createElement("div")
            shell.dataset.key = "host-shell"
            shell.appendChild(renderCommandPalette())
            const dialogSpec = resolveDialogSpec(state, dialogSpecs)
            const inlineTaskDetail = isInlineTaskDetail(state, dialogSpec)
            appendPanel(shell, dialogSpec, inlineTaskDetail)
            if (state.dialog && dialogSpec && !inlineTaskDetail) appendDialog(shell, dialogSpec, state)
            appendToast(shell)
            appendSelect(shell)
            appendPrompt(shell)
            appendConfirm(shell)
            appendAlert(shell)
            if (brokenLayout) applyBrokenLayout(shell)
            if (stackedLayout) applyStackedLayout(shell)
            if (legacyDesign) applyLegacyDesign(shell)
            if (hostRoot.firstChild && sameNodeShape(hostRoot.firstChild, shell)) {
                patchNode(hostRoot.firstChild, shell)
            } else {
                hostRoot.replaceChildren(shell)
            }
        }

        /** @type {Services} */
        const services = {
            Server: {
                async RpcAsync(rpcId, method, input, options) {
                    if (fixtureState === "loading") return /** @type {Promise<unknown>} */ (new Promise(() => {}))
                    if (fixtureState === "error") {
                        return { ok: false, status: 503, json: { error: "board unavailable" }, text: "", error: "" }
                    }
                    if (fixtureState === "timeout") {
                        // The real host reports its request deadline as a bare
                        // "timeout"; the panel must translate it into next steps.
                        return { ok: false, status: 500, json: { error: "timeout" }, text: "", error: "" }
                    }
                    /**
                     * @param {unknown} value
                     * @returns {RpcResult}
                     */
                    const output = (value) => ({
                        ok: true,
                        status: 200,
                        json: { output: value },
                        text: "",
                        error: "",
                    })
                    if (method === "loop" && loopMode) return output(fixtureLoopReply())
                    if (fixtureState === "missing") {
                        if (method === "ensure") {
                            return output({
                                ok: true,
                                root: routedDirectory,
                                initialized: Boolean(globalScope.__fleetMissingReady),
                                version: "0.8.23",
                                protocol: 12,
                                restarted: false,
                            })
                        }
                    }
                    const directory =
                        isRecord(options) && typeof options.directory === "string" ? options.directory : ""
                    const query = directory ? `?location%5Bdirectory%5D=${encodeURIComponent(directory)}` : ""
                    const res = await fetch(
                        `/api/rpc/${encodeURIComponent(rpcId)}/${encodeURIComponent(method)}${query}`,
                        {
                            method: "POST",
                            headers: { "content-type": "application/json" },
                            body: JSON.stringify({ input }),
                        },
                    )
                    const text = await res.text()
                    /** @type {unknown} */
                    let json
                    try {
                        json = JSON.parse(text)
                    } catch {
                        json = null
                    }
                    return { ok: res.ok, status: res.status, json, text, error: "" }
                },
            },
            Layout: {
                TogglePanel(id) {
                    if (id !== "fleet") return
                    if (state.panelOpen) closePanel()
                    else openPanel("side", undefined)
                },
                OpenPanel(id, opts) {
                    if (id !== "fleet") return
                    state.dialog = null
                    const sessionId = isRecord(opts) && typeof opts.sessionId === "string" ? opts.sessionId : undefined
                    openPanel("side", sessionId)
                },
                Narrow() {
                    return state.narrow
                },
            },
            Sessions: {
                Routed() {
                    return state.routedSession
                },
                RoutedChanged: {
                    Connect(listener) {
                        state.routedChanged = listener
                        return {
                            Disconnect() {
                                return undefined
                            },
                        }
                    },
                },
            },
            Tabs: {
                List() {
                    return state.tabs
                },
                Open(opts) {
                    if (isRecord(opts) && typeof opts.sessionId === "string" && opts.sessionId) {
                        state.tabs.push({ sessionId: opts.sessionId })
                    }
                    render()
                },
            },
            Dialog: {
                Open(id, data) {
                    if (id !== "task" && id !== "text") state.panelOpen = false
                    state.dialog = { id, data: data || {} }
                    render()
                },
                Close() {
                    state.dialog = null
                    render()
                },
                PromptAsync(options) {
                    if (params.has("prompt")) return Promise.resolve(promptAnswer)
                    return new Promise((resolve) => {
                        state.prompt = {
                            title: optionString(options, "title"),
                            placeholder: optionString(options, "placeholder"),
                            value: optionString(options, "initial") ?? "",
                            resolve,
                        }
                        render()
                    })
                },
                ConfirmAsync(options) {
                    return new Promise((resolve) => {
                        state.confirm = {
                            title: optionString(options, "title"),
                            body: optionString(options, "body"),
                            confirmLabel: optionString(options, "confirmLabel"),
                            resolve,
                        }
                        render()
                    })
                },
                AlertAsync(options) {
                    return new Promise((resolve) => {
                        state.alert = {
                            title: optionString(options, "title"),
                            body: optionString(options, "body"),
                            resolve: () => {
                                resolve()
                            },
                        }
                        render()
                    })
                },
                SelectAsync(options) {
                    return new Promise((resolve) => {
                        state.select = {
                            title: optionString(options, "title"),
                            options: selectOptions(options),
                            value: optionValue(options, "value"),
                            resolve,
                        }
                        render()
                    })
                },
            },
            Toast: {
                Show(options) {
                    const variant = isRecord(options) ? options.variant : undefined
                    if (!isSupportedToastVariant(variant)) {
                        throw new Error(
                            `unsupported Desktop toast variant: ${typeof variant === "string" ? variant : typeof variant}`,
                        )
                    }
                    state.toast = isRecord(options)
                        ? {
                              title: optionString(options, "title"),
                              body: optionString(options, "body"),
                              variant: optionString(options, "variant"),
                              icon: optionString(options, "icon"),
                          }
                        : null
                    render()
                },
            },
        }

        /** @type {FixtureContext} */
        const ctx = {
            CreateSignal() {
                return {
                    Version() {
                        return version
                    },
                    Fire() {
                        version += 1
                        render()
                    },
                    Connect() {
                        return {
                            Disconnect() {
                                return undefined
                            },
                        }
                    },
                }
            },
            Disposing: {
                Connect(listener) {
                    disposingListeners.push(listener)
                    return {
                        Disconnect() {
                            return undefined
                        },
                    }
                },
            },
            GetService(name) {
                return /** @type {Record<string, unknown>} */ (services)[name]
            },
            AddCommand(spec) {
                commands.push(spec)
                return {}
            },
            AddPanel(spec) {
                panelSpec = spec
                return {}
            },
            AddDialog(spec) {
                dialogSpecs.set(spec.id, spec)
                return {}
            },
        }

        try {
            const half = load(fixtureManifest.entry)
            if (!isSetupModule(half)) throw new Error("plugin entry module must export setup")
            half.setup(ctx)
            render()
            if (mode === "error") {
                globalScope.__fleetHost = { ready: true, error: "test host error" }
                return
            }
            const currentPanel = /** @type {PanelSpec | null} */ (panelSpec)
            globalScope.__fleetHost = {
                ready: true,
                error: "",
                state,
                commands: commands.map((command) => command.id),
                panelId: currentPanel && currentPanel.id,
                dialogId: dialogSpecs.has("board") ? "board" : undefined,
                dialog: services.Dialog,
                layout: services.Layout,
                toast: services.Toast,
                version: () => version,
                dismissDialog() {
                    const id = state.dialog ? state.dialog.id : null
                    const spec = id ? dialogSpecs.get(id) : null
                    state.dialog = null
                    if (spec && typeof spec.onDismiss === "function") spec.onDismiss()
                    render()
                    return id
                },
                dispose(reason) {
                    for (const listener of disposingListeners) listener(reason || "reload")
                },
            }
        } catch (err) {
            recordError(err)
        }
    }
    boot().catch(handleBootFailure)
}

globalScope.bootFixtureHost = bootFixtureHost
