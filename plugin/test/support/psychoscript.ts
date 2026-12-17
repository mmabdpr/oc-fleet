import { readFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import vm from "node:vm"

// Test support for the zero-build Psychoscript GUI modules. The host runs
// these files as CommonJS through its own loader; this loader mirrors that
// contract in-process so tests exercise the exact packaged source while V8
// coverage still attributes execution to the real file paths.

const pluginRoot = fileURLToPath(new URL("../../", import.meta.url))

export function psychoscriptPath(name: string): string {
    return join(pluginRoot, "gui", name)
}

export type LoadPsychoscriptOptions = {
    modules?: Readonly<Record<string, unknown>>
}

export function loadPsychoscript<T>(entryPath: string, options: LoadPsychoscriptOptions = {}): T {
    const cache = new Map<string, { exports: unknown }>()
    const load = (filePath: string): unknown => {
        const resolved = resolve(filePath)
        const cached = cache.get(resolved)
        if (cached) return cached.exports
        const module = { exports: {} }
        cache.set(resolved, module)
        const source = readFileSync(resolved, "utf8")
        const wrapper = vm.compileFunction(source, ["exports", "require", "module", "__filename", "__dirname"], {
            filename: resolved,
        })
        const requireFromModule = (specifier: string): unknown => {
            if (options.modules && Object.prototype.hasOwnProperty.call(options.modules, specifier)) {
                return options.modules[specifier]
            }
            if (specifier.startsWith(".")) {
                const target = specifier.endsWith(".js") ? specifier : `${specifier}.js`
                return load(resolve(dirname(resolved), target))
            }
            throw new Error(`unexpected require("${specifier}") from ${resolved}`)
        }
        wrapper(module.exports, requireFromModule, module, resolved, dirname(resolved))
        return module.exports
    }
    return load(entryPath) as T
}

export type RpcTransportRequest = {
    rpcId: string
    method: string
    input: Record<string, unknown>
    directory: string
}

export type OwnedRpcResponse = {
    ok: boolean
    status: number
    json?: unknown
    text: string
    error?: string
}

export type RpcTransport = {
    send(request: RpcTransportRequest): Promise<OwnedRpcResponse>
}

export type BridgeModule = {
    QUERY_METHODS: readonly string[]
    COMMAND_METHODS: readonly string[]
    createRpcBridge(options: { transport?: RpcTransport }): {
        query: {
            ping(root: string): Promise<unknown>
            ensure(root: string): Promise<unknown>
            loop(root: string): Promise<unknown>
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
        command: {
            tick(root: string, options?: { force?: boolean; parent?: string }): Promise<unknown>
            pause(root: string): Promise<unknown>
            resume(root: string): Promise<unknown>
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
    }
}

export type ShellState = {
    phase: "idle" | "loading" | "ready" | "error"
    directory: string
    initialized: boolean
    loop: { paused: boolean; ticks: number } | null
    notice: string
    error: string
    busy: boolean
    version: number
}

export type PanelModel = {
    version: string
    lines: Array<{ key: string; text: string; color: string }>
    busy: boolean
    canAct: boolean
}

export type ShellQueryPort = {
    ensure(root: string): Promise<{ initialized?: boolean }>
    loop(root: string): Promise<{ paused: boolean; ticks: number }>
}

export type ShellCommandPort = {
    tick(
        root: string,
        options?: { force?: boolean; parent?: string },
    ): Promise<{ started: boolean; session?: string; reason?: string }>
    pause(root: string): Promise<unknown>
    resume(root: string): Promise<unknown>
}

export type ShellController = {
    state(): ShellState
    refresh(directory: unknown): Promise<ShellState>
    runTick(): Promise<ShellState>
    pauseFleet(): Promise<ShellState>
    resumeFleet(): Promise<ShellState>
}

export type ShellModule = {
    initialShellState(): ShellState
    panelModel(state: ShellState, signalVersion: number): PanelModel
    createShellController(ports?: {
        bridge?: { query?: ShellQueryPort; command?: ShellCommandPort }
        onChange?: (state: ShellState) => void
    }): ShellController
}

export type HostModule = {
    COMMAND_ID: string
    PANEL_ID: string
    mapResponse(response: {
        ok: boolean
        status: number
        json?: unknown
        text: string
        error?: string
    }): OwnedRpcResponse
    createPsychoscriptHost(
        ctx: PsychoscriptHostContext,
        ui: FakeUi,
        task: { spawn(callback: () => unknown): unknown },
    ): {
        transport: RpcTransport
        signal: { fire(): void; version(): number }
        spawn(callback: () => unknown): void
        togglePanel(): void
        onRoutedChanged(listener: (session: RoutedSession | null) => void): void
        addPanel(spec: PsychoscriptPanelSpec): unknown
        addCommand(spec: PsychoscriptCommandSpec): unknown
        renderPanel(view: FakeView, model: PanelModel, handlers: PanelHandlers): FakeUiNode
    }
}

export type RoutedSession = { id: string; directory: string }

export type PsychoscriptPanelProps = {
    sessionId: string
    directory: string
    active?: boolean
    placement?: "side" | "mobile"
}

export type FakeUiNode = {
    type: string
    props: Record<string, unknown>
    text?: string
    children?: FakeUiNode[]
}

export type FakeUi = {
    col(props: Record<string, unknown>, children: FakeUiNode[]): FakeUiNode
    row(props: Record<string, unknown>, children: FakeUiNode[]): FakeUiNode
    text(text: string, props: Record<string, unknown>): FakeUiNode
    button(props: Record<string, unknown>): FakeUiNode
}

export function createFakeUi(): FakeUi {
    return {
        col: (props, children) => ({ type: "col", props, children }),
        row: (props, children) => ({ type: "row", props, children }),
        text: (text, props) => ({ type: "text", props, text }),
        button: (props) => ({ type: "button", props }),
    }
}

export type FakeView = {
    dark: boolean
    reducedMotion: boolean
    Memo(key: string, version: string | number, build: () => FakeUiNode | null | undefined): FakeUiNode | null
    Handler(callback: (...args: unknown[]) => unknown): (...args: unknown[]) => unknown
}

export function createFakeView(): {
    view: FakeView
    memos: Array<{ key: string; version: string | number }>
    handlerCount: () => number
} {
    const memos: Array<{ key: string; version: string | number }> = []
    let handlers = 0
    return {
        view: {
            dark: true,
            reducedMotion: false,
            Memo(key, version, build) {
                memos.push({ key, version })
                return build() ?? null
            },
            Handler(callback) {
                handlers += 1
                return (...args: unknown[]) => callback(...args)
            },
        },
        memos,
        handlerCount: () => handlers,
    }
}

export type PanelHandlers = {
    refresh: () => void
    tick: () => void
    pause: () => void
    resume: () => void
}

export type PsychoscriptPanelSpec = {
    id: string
    title: string
    description?: string
    icon?: string
    order?: number
    mobile?: { title: string; order: number; kind: "tab" | "menu" | "drawer"; icon?: string; cached?: boolean }
    render(view: FakeView, props: PsychoscriptPanelProps): FakeUiNode | null | undefined
    onFocus?(props: PsychoscriptPanelProps): void
}

export type PsychoscriptCommandSpec = {
    id: string
    title: string
    description?: string
    keywords?: string
    section?: string
    slash?: { name: string }
    requiresSession?: boolean
    run(input?: string): unknown
}

export type FakeHostResponse = {
    ok: boolean
    status: number
    json?: unknown
    text: string
    error?: string
}

export type RpcCallRecord = {
    rpcId: string
    method: string
    input: Record<string, unknown>
    options?: { directory?: string }
}

export type PsychoscriptHostContext = {
    GetService(name: string): unknown
    CreateSignal(): { Fire(): void; Version(): number }
    AddPanel(spec: PsychoscriptPanelSpec): { Withdraw(): void; Refresh(): void }
    AddCommand(spec: PsychoscriptCommandSpec): { Withdraw(): void; Refresh(): void }
}

export type PsychoscriptHostFixture = {
    ctx: PsychoscriptHostContext
    panels: PsychoscriptPanelSpec[]
    commands: PsychoscriptCommandSpec[]
    rpcCalls: RpcCallRecord[]
    layoutCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }>
    routedListeners: Array<(session: RoutedSession | null) => void>
    contributions: Array<{ Withdraw(): void; Refresh(): void }>
    signalFires: () => number
    setRouted(session: RoutedSession | null): void
    emitRouted(session: RoutedSession | null): void
}

export class PsychoscriptHostUnavailableError extends Error {
    constructor(message: string) {
        super(message)
        this.name = "PsychoscriptHostUnavailableError"
    }
}

export function defaultRpcOutput(request: { method: string; input: Record<string, unknown> }): unknown {
    switch (request.method) {
        case "ping":
            return { ok: true, root: request.input.root, initialized: true }
        case "ensure":
            return {
                ok: true,
                root: request.input.root,
                initialized: true,
                version: "1.0.0",
                protocol: 1,
                restarted: false,
            }
        case "loop":
            return { paused: false, ticks: 3 }
        case "tick":
            return { started: true, session: "ses_loop" }
        case "pause":
            return { paused: true }
        case "resume":
            return { paused: false }
        case "call":
            return { result: { method: request.input.method, params: request.input.params ?? {} } }
        default:
            throw new Error(`unexpected RPC method: ${request.method}`)
    }
}

export function createPsychoscriptHostFixture(
    options: {
        rpc?: (call: RpcCallRecord) => FakeHostResponse | Promise<FakeHostResponse>
        layoutError?: Error
    } = {},
): PsychoscriptHostFixture {
    const panels: PsychoscriptPanelSpec[] = []
    const commands: PsychoscriptCommandSpec[] = []
    const rpcCalls: RpcCallRecord[] = []
    const layoutCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }> = []
    const routedListeners: Array<(session: RoutedSession | null) => void> = []
    const contributions: Array<{ Withdraw(): void; Refresh(): void }> = []
    let routed: RoutedSession | null = null
    let signalFires = 0

    const services: Record<string, unknown> = {
        Server: {
            async RpcAsync(
                rpcId: string,
                method: string,
                input: Record<string, unknown>,
                requestOptions?: { directory?: string },
            ) {
                const call: RpcCallRecord = { rpcId, method, input, options: requestOptions }
                rpcCalls.push(call)
                if (options.rpc) return await options.rpc(call)
                return {
                    ok: true,
                    status: 200,
                    json: { output: defaultRpcOutput(call) },
                    text: "",
                }
            },
        },
        Layout: {
            TogglePanel(panelId: string, panelOptions?: Record<string, unknown>) {
                layoutCalls.push({ panelId, options: panelOptions })
                if (options.layoutError) throw options.layoutError
            },
        },
        Sessions: {
            Routed() {
                return routed
            },
            RoutedChanged: {
                Connect(listener: (session: RoutedSession | null) => void) {
                    routedListeners.push(listener)
                    return { Disconnect() {} }
                },
            },
        },
    }

    const ctx: PsychoscriptHostContext = {
        GetService(name) {
            const service = services[name]
            if (!service) throw new Error(`missing host service: ${name}`)
            return service
        },
        CreateSignal() {
            let version = 0
            return {
                Fire() {
                    version += 1
                    signalFires += 1
                },
                Version() {
                    return version
                },
            }
        },
        AddPanel(spec) {
            panels.push(spec)
            const contribution = { Withdraw() {}, Refresh() {} }
            contributions.push(contribution)
            return contribution
        },
        AddCommand(spec) {
            commands.push(spec)
            const contribution = { Withdraw() {}, Refresh() {} }
            contributions.push(contribution)
            return contribution
        },
    }

    return {
        ctx,
        panels,
        commands,
        rpcCalls,
        layoutCalls,
        routedListeners,
        contributions,
        signalFires: () => signalFires,
        setRouted(session) {
            routed = session
        },
        emitRouted(session) {
            routed = session
            for (const listener of routedListeners) listener(session)
        },
    }
}

// Failure doubles raise the responses the pinned Psychoscript host contract
// allows. The RPC double models a failing server response; the layout double
// models a command whose host service rejects.
export function failingRpcServer(): FakeHostResponse {
    return { ok: false, status: 503, text: "unavailable", error: "server offline" }
}

export function createFailingRpcHostFixture(): PsychoscriptHostFixture {
    return createPsychoscriptHostFixture({ rpc: failingRpcServer })
}

export function createFailingLayoutHostFixture(): PsychoscriptHostFixture {
    return createPsychoscriptHostFixture({
        layoutError: new PsychoscriptHostUnavailableError("layout service unavailable"),
    })
}

export type FakeTask = {
    task: { spawn(callback: () => unknown): { cancel(): void } }
    queue: Array<() => unknown>
    runNext(): Promise<unknown>
    runAll(): Promise<void>
}

export function createFakeTask(): FakeTask {
    const queue: Array<() => unknown> = []
    return {
        task: {
            spawn(callback) {
                queue.push(callback)
                return { cancel() {} }
            },
        },
        queue,
        async runNext() {
            const callback = queue.shift()
            if (!callback) throw new Error("no queued task")
            return await callback()
        },
        async runAll() {
            while (queue.length > 0) {
                const callback = queue.shift()
                if (callback) await callback()
            }
        },
    }
}

export function withGlobalPsychoscriptTask<T>(task: { spawn(callback: () => unknown): unknown }, run: () => T): T {
    const globals = globalThis as { task?: unknown }
    const previous = globals.task
    globals.task = task
    try {
        return run()
    } finally {
        globals.task = previous
    }
}

export function findUiNode(node: FakeUiNode | null | undefined, key: string): FakeUiNode | undefined {
    if (!node) return undefined
    if (node.props.key === key) return node
    for (const child of node.children ?? []) {
        const found = findUiNode(child, key)
        if (found) return found
    }
    return undefined
}
