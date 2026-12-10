import { For, Show, createEffect, createSignal, onCleanup, onMount } from "solid-js"
import { Schema } from "effect"
import { Command, MenuItem, Panel, Plugin, TitlebarItem, usePlugin } from "@opencode/plugin/gui"
import { FleetGui, callServer, clearInbox } from "./gui-ipc"
import { versionLabel } from "./version-label"
import { isFleetMissingError, isFleetUninitialized } from "./fleet-state"
import { detailMeta, deliveryView } from "./ui-model"
import { chooseFleetCommand, chooseTaskAction, runTaskAction, type ActionApi, type SelectOption } from "./ui-actions"

type Status = {
    root: string
    counts: Record<string, number>
    wip: { doing: number; max: number; load: number; max_load: number; mode: string }
    capacity?: { reason?: string; hard_block?: boolean }
    needs_tick: boolean
    reasons: string[]
    paused?: boolean
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
    loading_log?: string
    in_flight: Array<{ id: string; title: string; size: string; owner?: string }>
    reviews_pending: Array<{
        id: string
        title: string
        approvals: number
        required: number
        verified: boolean
    }>
    ready: Array<{ id: string; title: string; size: string; risk: string; claimable: boolean }>
    blocked: Array<{ id: string; title: string; reason?: string }>
    done_unintegrated: Array<{ id: string; title: string }>
    expired_leases: string[]
}

type Task = { id: string; title: string; status: string }

type LoopInfo = {
    paused: boolean
    session?: string
    parent?: string
    title?: string
    running?: boolean
    ticks?: number
}

type EngineEnsure = {
    ok: boolean
    root: string
    initialized: boolean
    version: string
    protocol: number
    restarted: boolean
}

type Delivery = {
    url?: string
    provider?: string
    pull_request_number?: number
    checks_state?: string
    checks_total?: number
    checks_passing?: number
    checks_failing?: number
    checks_pending?: number
    review_state?: string
    approvals?: number
    changes_requested?: number
    mergeable?: string
    merge_state?: string
    merged?: boolean
    merged_at?: string
    merge_sha?: string
}

type BoardTask = {
    id: string
    title: string
    status: string
    size: string
    risk: string
    priority: number
    approvals: number
    review_count: number
    deps: string[]
    blocked_reason?: string
    lease_expired: boolean
    integrated_at?: string
    owner?: string
    updated_at: string
    delivery?: Delivery
}

type TaskLink = { id: string; title: string; status: string }

type ReviewRecord = {
    id: number
    at: string
    model_family: string
    model_id?: string
    verdict: string
    summary: string
    findings: string
    session?: string
    head_sha?: string
}

type VerificationRecord = {
    id: number
    at: string
    status: string
    evidence: string
    session?: string
    head_sha?: string
}

type TaskEventRecord = {
    id: number
    at: string
    kind: string
    actor?: string
    data?: unknown
}

type TaskDetail = {
    id: string
    title: string
    status: string
    body?: string
    acceptance?: string
    checkpoint?: string
    touches: string[]
    size: string
    risk: string
    priority: number
    review_count: number
    verify_required: boolean
    owner?: string
    owner_session?: string
    lease_until?: string
    worktree?: string
    branch?: string
    head_sha?: string
    integration_sha?: string
    attempts: number
    block_count: number
    blocked_reason?: string
    parent_id?: string
    children?: TaskLink[]
    iteration: number
    created_at: string
    updated_at: string
    completed_at?: string
    integrated_at?: string
    deps: string[]
    dependents: string[]
    deps_done: boolean
    approvals: number
    approving_families: string[]
    review_total: number
    verified: boolean
    lease_expired: boolean
    can_finish: boolean
    delivery?: Delivery
    sync_reference?: string
    reviews?: ReviewRecord[]
    verifications?: VerificationRecord[]
    events?: TaskEventRecord[]
}

type ProjectRule = {
    id: string
    title: string
    text: string
    kind: string
    severity: string
    enforcement: string
    check?: string
    scope: string[]
    source: string
    source_task?: string
    prevention_task?: string
    created_at: string
    updated_at: string
    active: boolean
}

type RulesResponse = {
    count: number
    rules: ProjectRule[]
    markdown: string
}

type MarkdownBlock = {
    kind: "heading" | "text" | "bullet" | "code"
    level?: number
    text: string
}

const definition = Plugin.define({
    i18n: {
        en: {
            title: "Fleet",
            "panel.title": "Fleet board",
            "command.open": "Open Fleet board",
            "command.view": "Fleet: Toggle board view",
            "command.run": "Fleet: Run tick",
            "command.loop": "Fleet: Open loop session",
            "command.pause": "Fleet: Pause auto ticks",
            "command.resume": "Fleet: Resume auto ticks",
            "command.add": "Fleet: Add task",
            "command.context": "Fleet: Repository context",
            "board.refresh": "Refresh",
            "board.viewSide": "Side panel",
            "board.viewPopup": "Popup",
            "board.run": "Run tick",
            "board.pause": "Pause ticks",
            "board.resume": "Resume ticks",
            "board.add": "Add task",
            "board.rules": "Rules",
            "board.empty": "No tasks yet.",
            "board.noSession": "Open a session first.",
            "board.loop": "Fleet loop",
            "board.openLoop": "Open loop",
            "board.openCoordinator": "Open coordinator",
            "board.returnCoordinator": "Return to coordinator",
            "board.search": "Filter tasks…",
            "board.noTasks": "No tasks",
            "board.notInitialized": "No Fleet board in this workspace",
            "board.notInitializedDetail": "Fleet is not initialized here. Run /fleet init to create a board.",
            "board.notInitializedWorkspace": "Workspace",
            "board.loadingEngine": "connecting to engine…",
            "board.loadingBoard": "loading board…",
            "board.loadingLoop": "loading loop…",
            "board.loading": "loading…",
            "board.refreshing": "refreshing…",
            "board.retry": "Retry",
        },
    },
})

export default Plugin.define({
    ...definition,
    main(ctx) {
        ctx.provide(FleetGui, {
            ensure: async (input) => await callServer(ctx, input.root, "ensure", {}),
            call: async (input) =>
                await callServer(ctx, input.root, "call", {
                    method: input.method,
                    params: input.params,
                }),
            tick: async (input) =>
                await callServer(ctx, input.root, "tick", {
                    force: input.force ?? true,
                    parent: input.parent,
                }),
            pause: async (input) => {
                const result = (await callServer(ctx, input.root, "pause", {})) as {
                    session?: string
                }
                if (result.session) {
                    await clearInbox(ctx, result.session).catch((error: unknown) => {
                        console.error(`[oc-fleet] cannot clear paused loop inbox: ${message(error)}`)
                    })
                }
                return result
            },
            resume: async (input) => await callServer(ctx, input.root, "resume", {}),
            loop: async (input) => await callServer(ctx, input.root, "loop", {}),
        })
    },
    setup(ctx) {
        const session = () => ctx.sessions.current()
        const view = ctx.storage.store("board-view", {
            schema: Schema.Struct({ mode: Schema.Literals(["side", "popup"]) }),
            initial: { mode: "side" as const },
        })
        const viewMode = () => view.value?.mode ?? "side"
        let boardDialog: { close: () => void } | undefined
        const panelKey = () => `${ctx.id}:board`
        const closePopup = () => {
            boardDialog?.close()
            boardDialog = undefined
        }
        const openPopup = (current: NonNullable<ReturnType<typeof session>>) => {
            closePopup()
            ctx.layout.close(panelKey(), current)
            boardDialog = ctx.dialogs.open((dialog) => (
                <BoardPopup
                    session={current}
                    onSwitchView={() => switchView(current)}
                    onClose={() => {
                        boardDialog = undefined
                        dialog.close()
                    }}
                />
            ))
        }
        const openSide = (current: NonNullable<ReturnType<typeof session>>) => {
            closePopup()
            if (!ctx.layout.side.opened(current)) ctx.layout.side.toggle(current)
            ctx.layout.open(panelKey(), current)
        }
        const open = () => {
            const current = session()
            if (!current) {
                void ctx.dialogs.alert({
                    title: ctx.t("title"),
                    description: ctx.t("board.noSession"),
                })
                return
            }
            if (viewMode() === "popup") openPopup(current)
            else openSide(current)
        }
        const switchView = (current = session()) => {
            if (!current) {
                void ctx.dialogs.alert({
                    title: ctx.t("title"),
                    description: ctx.t("board.noSession"),
                })
                return
            }
            const next = viewMode() === "side" ? "popup" : "side"
            view.update((draft) => {
                draft.mode = next
            })
            if (next === "popup") openPopup(current)
            else openSide(current)
            ctx.toast.show({
                title: ctx.t("title"),
                description:
                    next === "popup" ? "Fleet board opens as a popup." : "Fleet board opens in the side panel.",
                variant: "default",
            })
        }

        ctx.add(Panel, () => {
            const boardTab = {
                id: "board",
                title: ctx.t("panel.title"),
                closable: "hover" as const,
            } as const
            return {
                id: "board",
                region: "side" as const,
                width: 640,
                list: (input) => (input.open.includes("board") ? [boardTab] : []),
                render: (props) => (
                    <Board session={props.session} view="side" onSwitchView={() => switchView(props.session)} />
                ),
            }
        })

        ctx.add(Command, () => ({
            id: "open",
            title: ctx.t("command.open"),
            group: ctx.t("title"),
            slash: { name: "fleet" },
            run: open,
        }))

        ctx.add(Command, () => ({
            id: "view",
            title: ctx.t("command.view"),
            group: ctx.t("title"),
            run: () => switchView(),
        }))

        ctx.add(MenuItem, () => ({
            menu: "session.panel" as const,
            id: "board",
            title: ctx.t("panel.title"),
            icon: "folder" as const,
            description: "Kanban board",
            run: open,
        }))

        ctx.add(TitlebarItem, () => ({
            id: "fleet",
            label: "Fleet",
            title: ctx.t("command.open"),
            icon: "folder" as const,
            run: open,
        }))

        ctx.add(Command, () => ({
            id: "run",
            title: ctx.t("command.run"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) return
                try {
                    const result = (await ctx.main(FleetGui).tick({
                        root: current.directory,
                        force: true,
                        parent: current.id,
                    })) as { started: boolean; reason?: string }
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: result.started ? "Fleet tick started." : (result.reason ?? "Nothing to do."),
                        variant: result.started ? "success" : "default",
                    })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))

        ctx.add(Command, () => ({
            id: "loop",
            title: ctx.t("command.loop"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) {
                    void ctx.dialogs.alert({
                        title: ctx.t("title"),
                        description: ctx.t("board.noSession"),
                    })
                    return
                }
                try {
                    const loop = (await ctx.main(FleetGui).loop({ root: current.directory })) as LoopInfo
                    if (!loop.session) {
                        ctx.toast.show({
                            title: ctx.t("title"),
                            description: "No Fleet loop yet. Run a tick first.",
                            variant: "default",
                        })
                        return
                    }
                    ctx.tabs.open({ server: current.server.id, id: loop.session }, { focus: true })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))

        ctx.add(Command, () => ({
            id: "pause",
            title: ctx.t("command.pause"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) return
                try {
                    await ctx.main(FleetGui).pause({ root: current.directory })
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: "Auto ticks paused.",
                        variant: "success",
                    })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))

        ctx.add(Command, () => ({
            id: "resume",
            title: ctx.t("command.resume"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) return
                try {
                    await ctx.main(FleetGui).resume({ root: current.directory })
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: "Auto ticks resumed.",
                        variant: "success",
                    })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))

        ctx.add(Command, () => ({
            id: "add",
            title: ctx.t("command.add"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) return
                const title = await ctx.dialogs.prompt({
                    title: ctx.t("board.add"),
                    placeholder: "Thin vertical slice",
                })
                if (!title) return
                const acceptance = await ctx.dialogs.prompt({
                    title: "Acceptance criteria",
                    placeholder: "What must be true when this is done?",
                })
                try {
                    const response = (await ctx.main(FleetGui).call({
                        root: current.directory,
                        method: "add",
                        params: {
                            title,
                            acceptance: acceptance ?? "",
                            ready: Boolean(acceptance),
                        },
                    })) as { result: Task }
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: `${response.result.id} created.`,
                        variant: "success",
                    })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))

        ctx.add(Command, () => ({
            id: "context",
            title: ctx.t("command.context"),
            group: ctx.t("title"),
            run: async () => {
                const current = session()
                if (!current) {
                    void ctx.dialogs.alert({
                        title: ctx.t("title"),
                        description: ctx.t("board.noSession"),
                    })
                    return
                }
                try {
                    const response = (await ctx.main(FleetGui).call({
                        root: current.directory,
                        method: "context",
                        params: {},
                    })) as { result: { text?: string } }
                    await ctx.dialogs.alert({
                        title: ctx.t("command.context"),
                        description: response.result.text ?? "No context.",
                    })
                } catch (error) {
                    ctx.toast.show({
                        title: ctx.t("title"),
                        description: message(error),
                        variant: "error",
                    })
                }
            },
        }))
    },
})

function BoardPopup(props: {
    session: { directory: string; id: string; server: { id: string }; location?: unknown }
    onClose: () => void
    onSwitchView: () => void
}) {
    const ctx = usePlugin()
    return (
        <ctx.ui.Dialog
            title="Fleet board"
            description={props.session.directory}
            size="x-large"
            footer={
                <ctx.ui.Button size="small" variant="ghost" onClick={props.onClose}>
                    Close
                </ctx.ui.Button>
            }
        >
            <div
                style={{
                    display: "flex",
                    "flex-direction": "column",
                    height: "min(64vh, 540px)",
                    "min-height": "0",
                }}
            >
                <Board session={props.session} view="popup" onSwitchView={props.onSwitchView} />
            </div>
        </ctx.ui.Dialog>
    )
}

function Board(props: {
    session: { directory: string; id: string; server: { id: string }; location?: unknown }
    view?: "side" | "popup"
    onSwitchView?: () => void
}) {
    const ctx = usePlugin()
    const bridge = ctx.main(FleetGui)
    const call = (method: string, params: Record<string, unknown> = {}, root = props.session.directory) =>
        bridge.call({ root, method, params }) as Promise<{ result: unknown }>
    const logStage = (root: string, event: string, data: Record<string, unknown> = {}) => {
        // Diagnostics are fire-and-forget; a failed log must never block the board.
        void call("log", { event, session: props.session.id, ...data }, root).catch(() => undefined)
    }
    const [status, setStatus] = createSignal<Status | null>(null)
    const [tasks, setTasks] = createSignal<BoardTask[]>([])
    const [loop, setLoop] = createSignal<LoopInfo | null>(null)
    const [filter, setFilter] = createSignal("")
    const [busy, setBusy] = createSignal(false)
    const [refreshing, setRefreshing] = createSignal(false)
    const [fleetMissing, setFleetMissing] = createSignal(false)
    const [loaded, setLoaded] = createSignal(false)
    const [loadingStage, setLoadingStage] = createSignal("")
    const [spinner, setSpinner] = createSignal("⠋")
    const [error, setError] = createSignal<string | null>(null)
    const [detail, setDetail] = createSignal<TaskDetail | null>(null)
    const [detailId, setDetailId] = createSignal<string | null>(null)
    const [detailHistory, setDetailHistory] = createSignal<string[]>([])
    const [detailLoading, setDetailLoading] = createSignal(false)
    const [detailError, setDetailError] = createSignal<string | null>(null)
    const [rulesOpen, setRulesOpen] = createSignal(false)
    const [rules, setRules] = createSignal<ProjectRule[]>([])
    const [rulesLoading, setRulesLoading] = createSignal(false)
    const [rulesError, setRulesError] = createSignal<string | null>(null)
    let detailSeq = 0

    const closeDetail = () => {
        detailSeq += 1
        setDetail(null)
        setDetailId(null)
        setDetailHistory([])
        setDetailLoading(false)
        setDetailError(null)
    }

    const loadTask = async (id: string) => {
        const seq = ++detailSeq
        setDetailId(id)
        setDetail(null)
        setDetailLoading(true)
        setDetailError(null)
        try {
            const response = await call("show", { id, reviews: true })
            if (seq !== detailSeq) return
            setDetail(response.result as TaskDetail)
        } catch (cause) {
            if (seq !== detailSeq) return
            setDetailError(message(cause))
        } finally {
            if (seq === detailSeq) setDetailLoading(false)
        }
    }

    const openTask = async (id: string) => {
        setDetailHistory([])
        await loadTask(id)
    }

    const openLinkedTask = async (id: string) => {
        if (id === detailId()) return
        const current = detailId()
        if (current) {
            setDetailHistory((history) => [...history, current])
        }
        await loadTask(id)
    }

    const backDetail = async () => {
        const history = detailHistory()
        if (history.length === 0) return
        const target = history[history.length - 1]
        setDetailHistory(history.slice(0, -1))
        await loadTask(target)
    }

    const jumpDetail = async (id: string, index: number) => {
        if (id === detailId()) return
        const history = detailHistory()
        setDetailHistory(history.slice(0, index))
        await loadTask(id)
    }

    const taskLink = (id: string): TaskLink => {
        const known = tasks().find((item) => item.id === id)
        return { id, title: known?.title ?? id, status: known?.status ?? "unknown" }
    }

    const detailTrail = (): TaskLink[] => {
        const current = detailId()
        return [...detailHistory(), ...(current ? [current] : [])].map(taskLink)
    }

    const detailChildren = (): TaskLink[] => detail()?.children ?? (detail()?.dependents ?? []).map(taskLink)
    const detailDependencies = (): TaskLink[] => (detail()?.deps ?? []).map(taskLink)

    const loadRules = async () => {
        setRulesLoading(true)
        setRulesError(null)
        try {
            const response = (await call("rules", { include_inactive: false })) as {
                result: RulesResponse
            }
            setRules(response.result.rules ?? [])
        } catch (cause) {
            setRulesError(message(cause))
        } finally {
            setRulesLoading(false)
        }
    }

    const openRules = () => {
        setRulesOpen(true)
        void loadRules()
    }

    const addRule = async () => {
        const title = await ctx.dialogs.prompt({
            title: "New project rule",
            placeholder: "Short name, e.g. no unnecessary heap allocations",
        })
        if (!title?.trim()) return
        const text = await ctx.dialogs.prompt({
            title: "Rule requirement",
            placeholder: "What must future work do or avoid?",
        })
        if (!text?.trim()) return
        const severity = await ctx.dialogs.select({
            title: "Severity",
            options: [
                { title: "Must", value: "must" },
                { title: "Should", value: "should" },
            ],
        })
        if (!severity) return
        const kind = await ctx.dialogs.select({
            title: "Rule kind",
            options: [
                { title: "Requirement", value: "requirement" },
                { title: "Policy", value: "policy" },
                { title: "Convention", value: "convention" },
                { title: "Prevention", value: "prevention" },
            ],
        })
        if (!kind) return
        const scope = await ctx.dialogs.prompt({
            title: "Scope globs",
            placeholder: "Comma-separated paths; blank = repo-wide",
        })
        const check = await ctx.dialogs.prompt({
            title: "Optional check command",
            placeholder: "Automated command that enforces this rule",
        })
        try {
            const response = (await call("rule_add", {
                title: title.trim(),
                text: text.trim(),
                severity,
                kind,
                scope: scope ?? "",
                check: check?.trim() || undefined,
                enforcement: check?.trim() ? "command" : "review",
                source: "user",
            })) as { result: ProjectRule }
            ctx.toast.show({
                title: ctx.t("title"),
                description: `${response.result.id} remembered.`,
                variant: "success",
            })
            await loadRules()
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        }
    }

    const archiveRule = async (rule: ProjectRule) => {
        const confirmed = await ctx.dialogs.confirm({
            title: `Archive ${rule.id}?`,
            description: rule.title,
            confirm: "Archive",
            danger: true,
        })
        if (!confirmed) return
        try {
            await call("rule_archive", { id: rule.id })
            await loadRules()
            ctx.toast.show({
                title: ctx.t("title"),
                description: `${rule.id} archived.`,
                variant: "success",
            })
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        }
    }

    createEffect(() => {
        if (loaded() && !refreshing()) return
        const frames = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"
        let index = 0
        const timer = setInterval(() => {
            index = (index + 1) % frames.length
            setSpinner(frames[index])
        }, 120)
        onCleanup(() => clearInterval(timer))
    })

    let refreshSeq = 0
    const markFleetMissing = () => {
        setFleetMissing(true)
        setLoaded(false)
        setTasks([])
        setStatus(null)
        setLoop(null)
        setError(null)
        setLoadingStage("")
        setRefreshing(false)
    }
    const refresh = async (root = props.session.directory, ensureEngine = false, silent = false) => {
        if (silent && (fleetMissing() || refreshing() || !loaded())) return
        const seq = ++refreshSeq
        const quiet = silent && loaded() && !fleetMissing()
        const started = Date.now()
        let refreshError: string | null = null
        let rows: number | undefined
        const trigger = quiet ? "timer" : ensureEngine ? "manual" : "session"
        if (!quiet) {
            setRefreshing(true)
            setError(null)
            if (ensureEngine) setFleetMissing(false)
        }
        logStage(root, "gui_refresh_start", { trigger, ensure: ensureEngine })
        try {
            if (!quiet) {
                setLoadingStage(ensureEngine ? ctx.t("board.loadingEngine") : ctx.t("board.loadingBoard"))
            }
            if (ensureEngine) {
                const ensureStarted = Date.now()
                logStage(root, "ensure_start", { method: "ensure" })
                try {
                    const response = (await bridge.call({
                        root,
                        method: "ensure",
                        params: {},
                    })) as { result?: EngineEnsure }
                    const engine = response.result
                    if (!engine) {
                        throw new Error("engine ensure returned no result")
                    }
                    if (seq !== refreshSeq) return
                    if (isFleetUninitialized(engine)) {
                        logStage(root, "ensure_end", {
                            method: "ensure",
                            ok: true,
                            initialized: false,
                            duration_ms: Date.now() - ensureStarted,
                            version: engine.version,
                            protocol: engine.protocol,
                            restarted: engine.restarted,
                        })
                        markFleetMissing()
                        return
                    }
                    if (!engine.ok) {
                        throw new Error(
                            `oc-fleet engine is not ready (${engine.version ?? "unknown"} · protocol ${engine.protocol ?? "unknown"})`,
                        )
                    }
                    logStage(root, "ensure_end", {
                        method: "ensure",
                        ok: true,
                        initialized: true,
                        duration_ms: Date.now() - ensureStarted,
                        version: engine.version,
                        protocol: engine.protocol,
                        restarted: engine.restarted,
                    })
                } catch (cause) {
                    logStage(root, "ensure_end", {
                        method: "ensure",
                        ok: false,
                        duration_ms: Date.now() - ensureStarted,
                        error: message(cause),
                    })
                    if (isFleetMissingError(cause)) {
                        markFleetMissing()
                        return
                    }
                    throw cause
                }
            }
            if (!quiet) setLoadingStage(ctx.t("board.loadingBoard"))
            const boardPromise = call("board_tasks", {}, root)
            const statusPromise = call("status", {}, root)
            const loopPromise = bridge.loop({ root }) as Promise<LoopInfo>
            const boardDone = boardPromise
                .then((taskResponse) => {
                    if (seq === refreshSeq) {
                        const taskRows = taskResponse.result as BoardTask[]
                        rows = taskRows.length
                        setTasks(taskRows)
                        setLoaded(true)
                        logStage(root, "board_loaded", {
                            rows,
                            duration_ms: Date.now() - started,
                        })
                        if (!quiet) setLoadingStage(ctx.t("board.loadingLoop"))
                    }
                    return taskResponse
                })
                .catch((cause: unknown) => {
                    if (seq === refreshSeq && isFleetMissingError(cause)) {
                        markFleetMissing()
                        return { result: [] }
                    }
                    throw cause
                })

            const [boardResult, statusResult, loopResult] = await Promise.allSettled([
                boardDone,
                statusPromise,
                loopPromise,
            ])
            if (seq !== refreshSeq || fleetMissing()) return
            if (boardResult.status === "rejected") throw boardResult.reason
            if (statusResult.status === "fulfilled") {
                setStatus(statusResult.value.result as Status)
            }
            if (loopResult.status === "fulfilled") {
                setLoop(loopResult.value)
                logStage(root, "loop_loaded", {
                    paused: loopResult.value.paused,
                    running: loopResult.value.running,
                    ticks: loopResult.value.ticks,
                    session: loopResult.value.session,
                })
            }
            if (statusResult.status === "rejected") {
                if (isFleetMissingError(statusResult.reason)) {
                    markFleetMissing()
                    return
                }
                throw statusResult.reason
            }
            if (loopResult.status === "rejected") {
                if (isFleetMissingError(loopResult.reason)) {
                    markFleetMissing()
                    return
                }
                throw loopResult.reason
            }
        } catch (cause) {
            refreshError = message(cause)
            if (seq === refreshSeq) {
                if (quiet) {
                    console.error(`[oc-fleet] background refresh failed: ${message(cause)}`)
                } else {
                    setError(message(cause))
                }
            }
        } finally {
            if (!quiet && seq === refreshSeq) {
                setRefreshing(false)
                setLoadingStage("")
            }
            logStage(root, "gui_refresh_end", {
                trigger,
                ok: refreshError === null,
                fleet_missing: fleetMissing(),
                error: refreshError ?? undefined,
                rows,
                duration_ms: Date.now() - started,
            })
        }
    }

    createEffect(() => {
        const root = props.session.directory
        setStatus(null)
        setTasks([])
        setLoop(null)
        setError(null)
        setFleetMissing(false)
        setLoaded(false)
        closeDetail()
        setRulesOpen(false)
        void refresh(root, true)
    })

    const openLoop = () => {
        const session = loop()?.session
        if (!session) return
        ctx.tabs.open({ server: props.session.server.id, id: session }, { focus: true })
    }

    const coordinator = () => {
        const parent = loop()?.parent
        return parent && parent !== props.session.id ? parent : undefined
    }

    const openCoordinator = () => {
        const parent = coordinator()
        if (!parent) return
        ctx.tabs.open({ server: props.session.server.id, id: parent }, { focus: true })
    }

    const coordinatorLabel = () =>
        loop()?.session === props.session.id ? ctx.t("board.returnCoordinator") : ctx.t("board.openCoordinator")

    const run = async () => {
        setBusy(true)
        try {
            const result = (await bridge.tick({
                root: props.session.directory,
                force: true,
                parent: props.session.id,
            })) as { started: boolean; reason?: string }
            ctx.toast.show({
                title: ctx.t("title"),
                description: result.started ? "Fleet tick started." : (result.reason ?? "Nothing to do."),
                variant: result.started ? "success" : "default",
            })
            await refresh()
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        } finally {
            setBusy(false)
        }
    }

    const togglePause = async () => {
        setBusy(true)
        try {
            if (status()?.paused) {
                await bridge.resume({ root: props.session.directory })
                ctx.toast.show({
                    title: ctx.t("title"),
                    description: "Auto ticks resumed.",
                    variant: "success",
                })
            } else {
                await bridge.pause({ root: props.session.directory })
                ctx.toast.show({
                    title: ctx.t("title"),
                    description: "Auto ticks paused.",
                    variant: "success",
                })
            }
            await refresh()
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        } finally {
            setBusy(false)
        }
    }

    const add = async () => {
        const title = await ctx.dialogs.prompt({
            title: ctx.t("board.add"),
            placeholder: "Thin vertical slice",
        })
        if (!title) return
        const acceptance = await ctx.dialogs.prompt({
            title: "Acceptance criteria",
            placeholder: "What must be true when this is done?",
        })
        try {
            const response = (await call("add", {
                title,
                acceptance: acceptance ?? "",
                ready: Boolean(acceptance),
            })) as { result: Task }
            ctx.toast.show({
                title: ctx.t("title"),
                description: `${response.result.id} created.`,
                variant: "success",
            })
            await refresh()
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        }
    }

    const search = async () => {
        const query = await ctx.dialogs.prompt({
            title: ctx.t("board.search"),
            placeholder: "id, title, or owner",
        })
        if (query !== undefined) setFilter(query)
    }

    const api = (): ActionApi => ({
        root: props.session.directory,
        call: async (method, params = {}) => (await call(method, params)).result,
        alert: (title, text) => ctx.dialogs.alert({ title, description: text }),
        confirm: (title, text, options) =>
            ctx.dialogs.confirm({
                title,
                description: text,
                confirm: options?.yes,
                cancel: options?.no,
            }),
        prompt: (title, options) =>
            ctx.dialogs.prompt({
                title,
                description: options?.description,
                placeholder: options?.placeholder,
                value: options?.value,
            }),
        select: <T,>(title: string, options: readonly SelectOption<T>[], current?: T) =>
            ctx.dialogs.select({ title, options, current }),
        toast: (text, variant = "info") =>
            ctx.toast.show({
                title: ctx.t("title"),
                description: text,
                variant: variant === "error" || variant === "success" ? variant : "default",
            }),
    })

    const reloadAfterAction = async () => {
        await refresh()
        const id = detailId()
        if (id) await loadTask(id)
    }

    const task = async (preset?: string) => {
        let id = preset
        if (!id) {
            let tasks: Task[]
            try {
                tasks = (await call("list", { include_archived: true })).result as Task[]
            } catch (cause) {
                ctx.toast.show({
                    title: ctx.t("title"),
                    description: message(cause),
                    variant: "error",
                })
                return
            }
            if (tasks.length === 0) {
                ctx.toast.show({ title: ctx.t("title"), description: ctx.t("board.empty") })
                return
            }
            id =
                (await ctx.dialogs.select({
                    title: "Fleet: select task",
                    options: tasks.map((item) => ({
                        title: `${item.id}  ${item.status}  ${item.title}`,
                        value: item.id,
                    })),
                })) ?? undefined
        }
        if (!id) return

        try {
            const detail = (await call("show", { id, reviews: true })).result as TaskDetail
            const action = await chooseTaskAction(api(), detail)
            if (!action) return
            if (action === "show") {
                await openTask(id)
                return
            }
            await runTaskAction(api(), detail, action, reloadAfterAction)
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        }
    }

    const fleetActions = async () => {
        try {
            const current =
                detail() ??
                (detailId()
                    ? ((await call("show", { id: detailId(), reviews: true })).result as TaskDetail)
                    : undefined)
            await chooseFleetCommand(api(), current, "gui", reloadAfterAction)
        } catch (cause) {
            ctx.toast.show({ title: ctx.t("title"), description: message(cause), variant: "error" })
        }
    }

    onMount(() => {
        const timer = setInterval(() => {
            void refresh(props.session.directory, false, true)
        }, 3000)
        onCleanup(() => clearInterval(timer))
    })

    const columns = [
        { id: "backlog", title: "Backlog" },
        { id: "ready", title: "Ready" },
        { id: "doing", title: "Doing" },
        { id: "review", title: "Review" },
        { id: "blocked", title: "Blocked" },
        { id: "done", title: "Done" },
        { id: "cancelled", title: "Cancelled" },
    ] as const

    const visible = (status: string) => {
        const query = filter().trim().toLowerCase()
        return tasks().filter((task) => {
            if (task.status !== status) return false
            if (query.length === 0) return true
            return `${task.id} ${task.title} ${task.owner ?? ""}`.toLowerCase().includes(query)
        })
    }

    const riskColor = (risk: string) => (risk === "risky" ? "#e06c75" : risk === "standard" ? "#61afef" : "#98c379")

    const s = {
        root: {
            display: "flex",
            "flex-direction": "column",
            gap: "8px",
            padding: "10px",
            "font-size": "12px",
            height: "100%",
            "min-height": "0",
            "box-sizing": "border-box",
        },
        header: {
            display: "flex",
            "flex-direction": "column",
            gap: "6px",
            "flex-shrink": "0",
        },
        row: { display: "flex", gap: "8px", "align-items": "center", "flex-wrap": "wrap" },
        muted: { color: "var(--text-weak, #888)" },
        heading: { "font-weight": "600", "font-size": "13px" },
        missing: {
            flex: "1",
            display: "flex",
            "flex-direction": "column",
            "align-items": "center",
            "justify-content": "center",
            gap: "8px",
            padding: "24px",
            "text-align": "center",
        },
        missingTitle: { "font-weight": "600", "font-size": "15px" },
        columns: {
            display: "flex",
            gap: "8px",
            flex: "1 1 0",
            "min-height": "0",
            "overflow-x": "auto",
            "overflow-y": "hidden",
            "align-items": "stretch",
            "padding-bottom": "4px",
        },
        column: {
            display: "flex",
            "flex-direction": "column",
            flex: "0 0 230px",
            "min-width": "230px",
            "max-height": "100%",
            background: "var(--surface, #141414)",
            border: "1px solid var(--border-weak, #2a2a2a)",
            "border-radius": "6px",
            overflow: "hidden",
        },
        columnHeader: {
            display: "flex",
            "justify-content": "space-between",
            "align-items": "center",
            padding: "7px 8px",
            "font-weight": "600",
            "border-bottom": "1px solid var(--border-weak, #2a2a2a)",
            "flex-shrink": "0",
        },
        cards: {
            display: "flex",
            "flex-direction": "column",
            gap: "6px",
            padding: "6px",
            "overflow-y": "auto",
            "min-height": "0",
            flex: "1 1 auto",
        },
        empty: { color: "var(--text-weak, #777)", padding: "8px 2px" },
        loadingRow: {
            display: "flex",
            gap: "6px",
            "align-items": "center",
            color: "var(--text-weak, #777)",
            "font-size": "12px",
            padding: "2px 0",
        },
        errorRow: {
            display: "flex",
            gap: "8px",
            "align-items": "center",
            "flex-wrap": "wrap",
        },
        skeleton: {
            height: "34px",
            "border-radius": "5px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
            opacity: "0.55",
        },
        card: {
            display: "flex",
            "flex-direction": "column",
            gap: "4px",
            padding: "7px 8px",
            "border-radius": "5px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
            cursor: "pointer",
        },
        cardTop: { display: "flex", gap: "5px", "align-items": "center", "flex-wrap": "wrap" },
        cardId: {
            "font-family": "monospace",
            "font-size": "11px",
            color: "var(--text-weak, #999)",
        },
        badge: {
            "font-size": "10px",
            padding: "0 4px",
            "border-radius": "3px",
            background: "var(--surface, #222)",
            border: "1px solid var(--border-weak, #3a3a3a)",
        },
        cardTitle: { "font-size": "12px", "line-height": "1.35", "word-break": "break-word" },
        cardMeta: {
            display: "flex",
            gap: "6px",
            "flex-wrap": "wrap",
            color: "var(--text-weak, #999)",
            "font-size": "10px",
        },
        danger: { color: "var(--text-danger, #e06c75)" },
        warning: { color: "var(--text-warning, #d19a66)" },
    } as const

    return (
        <div style={s.root}>
            <div style={s.header}>
                <div style={s.row}>
                    <span style={s.heading}>Fleet board</span>
                    <span style={s.muted}>{props.session.directory}</span>
                    <Show when={status()}>
                        <span style={s.muted}>
                            {`${status()?.paused ? "PAUSED · " : ""}${status()?.counts.ready ?? 0} ready · ${status()?.counts.doing ?? 0} doing · ${status()?.counts.review ?? 0} review · ${status()?.counts.blocked ?? 0} blocked · ${status()?.counts.done ?? 0} done`}
                        </span>
                        <span style={s.muted}>{versionLabel(status())}</span>
                    </Show>
                </div>

                <div style={s.row}>
                    <ctx.ui.Button size="small" onClick={() => void refresh(props.session.directory, true)}>
                        {ctx.t("board.refresh")}
                    </ctx.ui.Button>
                    <Show when={props.onSwitchView}>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => props.onSwitchView?.()}>
                            {props.view === "popup" ? ctx.t("board.viewSide") : ctx.t("board.viewPopup")}
                        </ctx.ui.Button>
                    </Show>
                    <Show when={!fleetMissing()}>
                        <ctx.ui.Button size="small" variant="contrast" busy={busy()} onClick={() => void run()}>
                            {ctx.t("board.run")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" onClick={() => void togglePause()}>
                            {status()?.paused ? ctx.t("board.resume") : ctx.t("board.pause")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" onClick={() => void add()}>
                            {ctx.t("board.add")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => void task()}>
                            Task actions
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => void fleetActions()}>
                            Fleet actions
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={openRules}>
                            {ctx.t("board.rules")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => void search()}>
                            {ctx.t("board.search")}
                        </ctx.ui.Button>
                        <Show when={filter().length > 0}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={() => setFilter("")}>
                                Clear filter
                            </ctx.ui.Button>
                        </Show>
                        <Show when={loop()?.session}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={openLoop}>
                                {ctx.t("board.openLoop")}
                            </ctx.ui.Button>
                        </Show>
                        <Show when={coordinator()}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={openCoordinator}>
                                {coordinatorLabel()}
                            </ctx.ui.Button>
                        </Show>
                    </Show>
                </div>

                <Show when={!fleetMissing()}>
                    <Show when={status()}>
                        <div style={s.muted}>
                            {`load ${status()?.wip.load ?? 0}/${status()?.wip.max_load ?? 0} (${status()?.wip.mode ?? "auto"}) · ${status()?.capacity?.reason ?? ""}`}
                        </div>
                        <div style={s.muted}>
                            {status()?.paused
                                ? `needs tick: suppressed (paused)${status()?.reasons.length ? ` · ${status()?.reasons.join("; ")}` : ""}${loop()?.session ? ` · loop ${loop()?.running ? "running" : "idle"}` : ""}`
                                : `needs tick: ${status()?.needs_tick ? "yes" : "no"}${status()?.reasons.length ? ` · ${status()?.reasons.join("; ")}` : ""}${loop()?.session ? ` · loop ${loop()?.running ? "running" : "idle"}` : ""}`}
                        </div>
                    </Show>

                    <Show when={refreshing() || !loaded()}>
                        <div style={s.loadingRow}>
                            <span>{spinner()}</span>
                            <span>{loadingStage() || ctx.t("board.loading")}</span>
                        </div>
                    </Show>

                    <Show when={error()}>
                        <div style={s.errorRow}>
                            <span style={s.danger}>{error()}</span>
                            <ctx.ui.Button
                                size="small"
                                variant="ghost"
                                onClick={() => void refresh(props.session.directory, true)}
                            >
                                {ctx.t("board.retry")}
                            </ctx.ui.Button>
                        </div>
                    </Show>
                </Show>
            </div>

            <Show when={fleetMissing()}>
                <div style={s.missing}>
                    <div style={s.missingTitle}>{ctx.t("board.notInitialized")}</div>
                    <div style={s.muted}>{`${ctx.t("board.notInitializedWorkspace")}: ${props.session.directory}`}</div>
                    <div style={s.muted}>{ctx.t("board.notInitializedDetail")}</div>
                </div>
            </Show>

            <Show when={!fleetMissing()}>
                <div style={s.columns}>
                    <For each={columns}>
                        {(column) => {
                            const items = () => visible(column.id)
                            return (
                                <div style={s.column}>
                                    <div style={s.columnHeader}>
                                        <span>{column.title}</span>
                                        <span style={s.muted}>{loaded() ? items().length : "…"}</span>
                                    </div>
                                    <div style={s.cards}>
                                        <Show when={!loaded()}>
                                            <For each={[0, 1, 2]}>{() => <div style={s.skeleton} />}</For>
                                        </Show>
                                        <Show when={loaded() && items().length === 0}>
                                            <div style={s.empty}>{ctx.t("board.noTasks")}</div>
                                        </Show>
                                        <Show when={loaded()}>
                                            <For each={items()}>
                                                {(item) => {
                                                    const required = item.review_count
                                                    return (
                                                        <div
                                                            style={{
                                                                ...s.card,
                                                                "border-left": `3px solid ${riskColor(item.risk)}`,
                                                            }}
                                                            onClick={() => void openTask(item.id)}
                                                        >
                                                            <div style={s.cardTop}>
                                                                <span style={s.cardId}>{item.id}</span>
                                                                <span style={s.badge}>{item.size}</span>
                                                                <span
                                                                    style={{
                                                                        ...s.badge,
                                                                        color: riskColor(item.risk),
                                                                    }}
                                                                >
                                                                    {item.risk}
                                                                </span>
                                                                <span style={s.badge}>P{item.priority}</span>
                                                            </div>
                                                            <div style={s.cardTitle}>{item.title}</div>
                                                            <div style={s.cardMeta}>
                                                                {item.owner ? <span>{item.owner}</span> : null}
                                                                {item.deps.length > 0 ? (
                                                                    <span>deps {item.deps.length}</span>
                                                                ) : null}
                                                                {required > 0 ? (
                                                                    <span>{`review ${item.approvals}/${required}`}</span>
                                                                ) : null}
                                                                {item.lease_expired ? (
                                                                    <span style={s.warning}>lease expired</span>
                                                                ) : null}
                                                                {item.integrated_at ? <span>integrated</span> : null}
                                                                {item.delivery?.pull_request_number ? (
                                                                    <span>{`PR #${item.delivery.pull_request_number} · CI ${item.delivery.checks_state ?? "?"} · review ${item.delivery.review_state ?? "?"}`}</span>
                                                                ) : null}
                                                            </div>
                                                            {item.blocked_reason ? (
                                                                <div
                                                                    style={s.danger}
                                                                >{`${item.status === "cancelled" ? "Cancelled" : "Blocked"}: ${item.blocked_reason}`}</div>
                                                            ) : null}
                                                        </div>
                                                    )
                                                }}
                                            </For>
                                        </Show>
                                    </div>
                                </div>
                            )
                        }}
                    </For>
                </div>
            </Show>

            <Show when={rulesOpen()}>
                <RulesPanel
                    rules={rules()}
                    loading={rulesLoading()}
                    error={rulesError()}
                    onClose={() => setRulesOpen(false)}
                    onRefresh={() => void loadRules()}
                    onAdd={() => void addRule()}
                    onArchive={(rule) => void archiveRule(rule)}
                    onOpenTask={(id) => {
                        setRulesOpen(false)
                        void openTask(id)
                    }}
                />
            </Show>

            <Show when={detailId()}>
                <TaskDetailPanel
                    id={detailId()!}
                    task={detail()}
                    loading={detailLoading()}
                    error={detailError()}
                    onClose={closeDetail}
                    onRefresh={() => void loadTask(detailId()!)}
                    onBack={() => void backDetail()}
                    canBack={detailHistory().length > 0}
                    trail={detailTrail()}
                    onTrail={(id, index) => void jumpDetail(id, index)}
                    childTasks={detailChildren()}
                    dependencyTasks={detailDependencies()}
                    onActions={() => {
                        const current = detail()?.id ?? detailId()
                        closeDetail()
                        if (current) void task(current)
                    }}
                    onOpenTask={(id) => void openLinkedTask(id)}
                />
            </Show>
        </div>
    )
}

function RulesPanel(props: {
    rules: ProjectRule[]
    loading: boolean
    error: string | null
    onClose: () => void
    onRefresh: () => void
    onAdd: () => void
    onArchive: (rule: ProjectRule) => void
    onOpenTask: (id: string) => void
}) {
    const ctx = usePlugin()

    const r = {
        backdrop: {
            position: "fixed" as const,
            top: "0",
            right: "0",
            bottom: "0",
            left: "0",
            "z-index": 82,
            background: "rgba(0, 0, 0, 0.58)",
            display: "flex",
            "align-items": "center",
            "justify-content": "center",
            padding: "24px",
        },
        panel: {
            display: "flex",
            "flex-direction": "column",
            width: "760px",
            "max-width": "92vw",
            "max-height": "86vh",
            background: "var(--surface, #141414)",
            border: "1px solid var(--border-weak, #333)",
            "border-radius": "10px",
            "box-shadow": "0 24px 80px rgba(0,0,0,0.55)",
            overflow: "hidden",
            "min-height": "0",
        },
        header: {
            display: "flex",
            "flex-direction": "column",
            gap: "9px",
            padding: "14px 18px 12px",
            "border-bottom": "1px solid var(--border-weak, #2a2a2a)",
            background: "var(--surface-raised, #1a1a1a)",
            "flex-shrink": "0",
        },
        row: { display: "flex", gap: "8px", "align-items": "center", "flex-wrap": "wrap" },
        spacer: { flex: "1 1 auto" },
        heading: { "font-size": "16px", "font-weight": "600" },
        muted: { color: "var(--text-weak, #888)", "font-size": "12px" },
        scroll: {
            display: "flex",
            "flex-direction": "column",
            gap: "10px",
            padding: "14px 18px 20px",
            "overflow-y": "auto" as const,
            flex: "1 1 auto",
            "min-height": "0",
        },
        card: {
            display: "flex",
            "flex-direction": "column",
            gap: "6px",
            padding: "10px 12px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
            "border-radius": "6px",
        },
        cardTop: { display: "flex", gap: "6px", "align-items": "center", "flex-wrap": "wrap" },
        id: { "font-family": "monospace", "font-size": "11px", color: "var(--text-weak, #999)" },
        title: { "font-size": "13px", "font-weight": "600", "line-height": "1.35" },
        text: { "font-size": "12px", "line-height": "1.5", "white-space": "pre-wrap" as const },
        badge: {
            "font-size": "10px",
            padding: "1px 6px",
            "border-radius": "4px",
            border: "1px solid var(--border-weak, #3a3a3a)",
            background: "var(--surface, #141414)",
            "text-transform": "uppercase" as const,
            "letter-spacing": "0.03em",
        },
        chips: { display: "flex", gap: "5px", "flex-wrap": "wrap" },
        chip: {
            "font-family": "monospace",
            "font-size": "10px",
            padding: "1px 5px",
            "border-radius": "3px",
            border: "1px solid var(--border-weak, #333)",
            color: "var(--text-weak, #aaa)",
        },
        link: {
            color: "var(--text-link, #4da3ff)",
            cursor: "pointer",
            "text-decoration": "underline",
            "font-family": "monospace",
            "font-size": "11px",
        },
        empty: { color: "var(--text-weak, #777)", "font-size": "12px", padding: "8px 0" },
        danger: { color: "var(--text-danger, #e06c75)", "font-size": "12px" },
    } as const

    return (
        <div style={r.backdrop} onClick={props.onClose}>
            <div style={r.panel} onClick={(event: MouseEvent) => event.stopPropagation()}>
                <div style={r.header}>
                    <div style={r.row}>
                        <span style={r.heading}>Project rules</span>
                        <span style={r.muted}>{`${props.rules.length} active`}</span>
                        <span style={r.spacer} />
                        <ctx.ui.Button size="small" onClick={props.onRefresh}>
                            Refresh
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="contrast" onClick={props.onAdd}>
                            Add rule
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={props.onClose}>
                            Close
                        </ctx.ui.Button>
                    </div>
                    <div style={r.muted}>
                        Durable constraints for future work. Must rules are included in every applicable task brief.
                    </div>
                </div>

                <div style={r.scroll}>
                    <Show when={props.error}>
                        <div style={r.danger}>{props.error}</div>
                    </Show>
                    <Show when={props.loading}>
                        <div style={r.muted}>Loading rules…</div>
                    </Show>
                    <Show when={!props.loading && props.rules.length === 0}>
                        <div style={r.empty}>
                            No project rules recorded. Use Add rule, or tell the fleet “remember this rule”.
                        </div>
                    </Show>

                    <For each={props.rules}>
                        {(rule) => (
                            <div style={r.card}>
                                <div style={r.cardTop}>
                                    <span style={r.id}>{rule.id}</span>
                                    <span
                                        style={{
                                            ...r.badge,
                                            color: rule.severity === "must" ? "#e06c75" : "#4da3ff",
                                        }}
                                    >
                                        {rule.severity}
                                    </span>
                                    <span style={r.badge}>{rule.kind}</span>
                                    <span style={r.badge}>{rule.enforcement}</span>
                                    <Show when={!rule.active}>
                                        <span style={r.badge}>archived</span>
                                    </Show>
                                    <span style={r.spacer} />
                                    <ctx.ui.Button size="small" variant="ghost" onClick={() => props.onArchive(rule)}>
                                        Archive
                                    </ctx.ui.Button>
                                </div>
                                <div style={r.title}>{rule.title}</div>
                                <div style={r.text}>{rule.text}</div>
                                <div style={r.chips}>
                                    <span style={r.chip}>
                                        {rule.scope.length > 0 ? rule.scope.join(", ") : "repo-wide"}
                                    </span>
                                    <Show when={rule.check}>
                                        <span style={r.chip}>{`check: ${rule.check}`}</span>
                                    </Show>
                                    <span style={r.chip}>{`source: ${rule.source}`}</span>
                                    <Show when={rule.source_task}>
                                        <div style={r.link} onClick={() => props.onOpenTask(rule.source_task!)}>
                                            {`from ${rule.source_task}`}
                                        </div>
                                    </Show>
                                    <Show when={rule.prevention_task}>
                                        <div style={r.link} onClick={() => props.onOpenTask(rule.prevention_task!)}>
                                            {`prevention ${rule.prevention_task}`}
                                        </div>
                                    </Show>
                                </div>
                            </div>
                        )}
                    </For>
                </div>
            </div>
        </div>
    )
}

function TaskDetailPanel(props: {
    id: string
    task: TaskDetail | null
    loading: boolean
    error: string | null
    onClose: () => void
    onRefresh: () => void
    onBack: () => void
    canBack: boolean
    trail: TaskLink[]
    onTrail: (id: string, index: number) => void
    childTasks: TaskLink[]
    dependencyTasks: TaskLink[]
    onActions: () => void
    onOpenTask: (id: string) => void
}) {
    const ctx = usePlugin()
    const task = () => props.task
    const meta = () => {
        const value = task()
        if (!value) return []
        const delivery = deliveryView(value.delivery)
        return [
            ...detailMeta(value),
            ["PR/MR", delivery?.url || "—"],
            ["CI", delivery?.checks ?? "—"],
            ["PR review", delivery?.review ?? "—"],
            ["Merged", delivery?.merged ? "merged" : "—"],
        ] as Array<[string, string]>
    }

    const d = {
        backdrop: {
            position: "fixed",
            top: "0",
            right: "0",
            bottom: "0",
            left: "0",
            "z-index": 80,
            background: "rgba(0, 0, 0, 0.58)",
            display: "flex",
            "align-items": "center",
            "justify-content": "center",
            padding: "24px",
        },
        panel: {
            display: "flex",
            "flex-direction": "column",
            width: "820px",
            "max-width": "92vw",
            "max-height": "86vh",
            background: "var(--surface, #141414)",
            border: "1px solid var(--border-weak, #3a3a3a)",
            "border-radius": "10px",
            "box-shadow": "0 24px 90px rgba(0, 0, 0, 0.62)",
            overflow: "hidden",
            "min-height": "0",
        },
        header: {
            display: "flex",
            "flex-direction": "column",
            gap: "8px",
            padding: "16px 20px 14px",
            "border-bottom": "1px solid var(--border-weak, #2a2a2a)",
            "flex-shrink": "0",
            background: "var(--surface, #141414)",
        },
        row: { display: "flex", gap: "8px", "align-items": "center", "flex-wrap": "wrap" },
        spacer: { flex: "1 1 auto" },
        id: { "font-family": "monospace", "font-size": "12px", color: "var(--text-weak, #999)" },
        title: { "font-size": "16px", "font-weight": "600", "line-height": "1.35" },
        badge: {
            "font-size": "10px",
            padding: "1px 6px",
            "border-radius": "4px",
            border: "1px solid var(--border-weak, #3a3a3a)",
            background: "var(--surface-raised, #1a1a1a)",
            "text-transform": "uppercase",
            "letter-spacing": "0.03em",
        },
        scroll: {
            flex: "1 1 auto",
            overflow: "auto",
            padding: "16px 20px 24px",
            display: "flex",
            "flex-direction": "column",
            gap: "18px",
            "min-height": "0",
        },
        section: { display: "flex", "flex-direction": "column", gap: "7px", "min-width": "0" },
        sectionTitle: {
            "font-size": "11px",
            "font-weight": "600",
            "text-transform": "uppercase",
            "letter-spacing": "0.06em",
            color: "var(--text-weak, #999)",
        },
        grid: {
            display: "grid",
            "grid-template-columns": "repeat(2, minmax(0, 1fr))",
            gap: "10px 18px",
        },
        metaRow: { display: "flex", "flex-direction": "column", gap: "2px", "min-width": "0" },
        label: { "font-size": "10px", color: "var(--text-weak, #888)" },
        value: { "font-size": "12px", "word-break": "break-word" },
        link: {
            "font-size": "12px",
            color: "var(--text-link, #4da3ff)",
            cursor: "pointer",
            "text-decoration": "underline",
            "word-break": "break-word",
        },
        muted: { color: "var(--text-weak, #888)", "font-size": "12px" },
        paragraph: {
            "font-size": "12px",
            "line-height": "1.55",
            "white-space": "pre-wrap",
            "overflow-wrap": "anywhere",
        },
        bullet: { "font-size": "12px", "line-height": "1.5", "padding-left": "10px" },
        code: {
            "font-family": "monospace",
            "font-size": "11px",
            "line-height": "1.45",
            "white-space": "pre-wrap",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2a2a2a)",
            "border-radius": "4px",
            padding: "8px",
            "overflow-x": "auto",
        },
        quote: {
            "font-size": "12px",
            "line-height": "1.5",
            "white-space": "pre-wrap",
            background: "var(--surface-raised, #1a1a1a)",
            "border-left": "3px solid var(--border-strong, #555)",
            "border-radius": "3px",
            padding: "8px 10px",
        },
        warning: {
            color: "var(--text-warning, #d19a66)",
            "font-size": "12px",
            "line-height": "1.45",
        },
        danger: {
            color: "var(--text-danger, #e06c75)",
            "font-size": "12px",
            "line-height": "1.45",
        },
        chips: { display: "flex", gap: "6px", "flex-wrap": "wrap" },
        crumbs: { display: "flex", gap: "6px", "align-items": "center", "flex-wrap": "wrap" },
        crumb: {
            "font-family": "monospace",
            "font-size": "11px",
            color: "var(--text-link, #4da3ff)",
            cursor: "pointer",
            "text-decoration": "underline",
        },
        crumbCurrent: {
            "font-family": "monospace",
            "font-size": "11px",
            color: "var(--text-weak, #999)",
        },
        crumbSeparator: { color: "var(--text-weak, #666)", "font-size": "11px" },
        linkGrid: {
            display: "grid",
            "grid-template-columns": "repeat(2, minmax(0, 1fr))",
            gap: "6px",
        },
        linkCard: {
            display: "flex",
            "flex-direction": "column",
            gap: "3px",
            padding: "7px 8px",
            "border-radius": "5px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
            cursor: "pointer",
            "min-width": "0",
        },
        linkHead: { display: "flex", gap: "6px", "align-items": "center" },
        linkTitle: { "font-size": "12px", "line-height": "1.35", "word-break": "break-word" },
        chip: {
            "font-family": "monospace",
            "font-size": "11px",
            padding: "2px 6px",
            "border-radius": "4px",
            border: "1px solid var(--border-weak, #333)",
            background: "var(--surface-raised, #1a1a1a)",
            cursor: "pointer",
        },
        review: {
            display: "flex",
            "flex-direction": "column",
            gap: "5px",
            padding: "8px 10px",
            "border-radius": "5px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
        },
        reviewHead: { display: "flex", gap: "8px", "align-items": "center", "flex-wrap": "wrap" },
        event: {
            display: "flex",
            gap: "8px",
            "align-items": "baseline",
            "font-size": "11px",
            color: "var(--text-weak, #999)",
        },
        eventKind: { color: "var(--text, #ddd)", "font-weight": "600", "min-width": "80px" },
        raw: { "font-size": "11px", color: "var(--text-weak, #888)" },
        empty: { "font-size": "12px", color: "var(--text-weak, #777)" },
    } as const

    return (
        <div style={d.backdrop} onClick={props.onClose}>
            <div style={d.panel} onClick={(event: MouseEvent) => event.stopPropagation()}>
                <div style={d.header}>
                    <div style={d.row}>
                        <span style={d.id}>{props.id}</span>
                        <Show when={task()}>
                            <span
                                style={{
                                    ...d.badge,
                                    color: statusTone(task()!.status),
                                    "border-color": statusTone(task()!.status),
                                }}
                            >
                                {task()!.status}
                            </span>
                        </Show>
                        <span style={d.spacer} />
                        <ctx.ui.Button size="small" variant="ghost" onClick={props.onClose}>
                            Close
                        </ctx.ui.Button>
                    </div>
                    <div style={d.title}>{task()?.title ?? "Loading task…"}</div>
                    <Show when={props.trail.length > 1}>
                        <div style={d.crumbs}>
                            <For each={props.trail}>
                                {(node, index) => (
                                    <>
                                        <Show when={index() > 0}>
                                            <span style={d.crumbSeparator}>›</span>
                                        </Show>
                                        <div
                                            style={node.id === props.id ? d.crumbCurrent : d.crumb}
                                            onClick={
                                                node.id === props.id ? undefined : () => props.onTrail(node.id, index())
                                            }
                                        >
                                            {node.id}
                                        </div>
                                    </>
                                )}
                            </For>
                        </div>
                    </Show>
                    <div style={d.row}>
                        <Show when={props.canBack}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={props.onBack}>
                                ← Back
                            </ctx.ui.Button>
                        </Show>
                        <ctx.ui.Button size="small" onClick={props.onRefresh} busy={props.loading}>
                            Refresh
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="contrast" onClick={props.onActions} disabled={!task()}>
                            Task actions
                        </ctx.ui.Button>
                        <Show when={task()}>
                            <span style={d.muted}>
                                {`${task()!.approvals}/${task()!.review_count} approvals`}
                                {task()!.verify_required
                                    ? ` · ${task()!.verified ? "verified" : "verification required"}`
                                    : ""}
                            </span>
                        </Show>
                    </div>
                </div>

                <div style={d.scroll}>
                    <Show when={props.error}>
                        <div style={d.danger}>{props.error}</div>
                    </Show>
                    <Show when={props.loading && !task()}>
                        <div style={d.muted}>Loading task details…</div>
                    </Show>
                    <Show when={task()}>
                        <Show when={task()!.blocked_reason}>
                            <div
                                style={d.warning}
                            >{`${task()!.status === "cancelled" ? "Cancelled" : "Blocked"}: ${task()!.blocked_reason}`}</div>
                        </Show>

                        <div style={d.grid}>
                            <For each={meta()}>
                                {([label, value]) => {
                                    const parent = label === "Parent" && value !== "—" && value !== props.id
                                    return (
                                        <div style={d.metaRow}>
                                            <span style={d.label}>{label}</span>
                                            <div
                                                style={parent ? d.link : d.value}
                                                onClick={parent ? () => props.onOpenTask(value) : undefined}
                                            >
                                                {value}
                                            </div>
                                        </div>
                                    )
                                }}
                            </For>
                        </div>

                        <Show when={(task()!.acceptance ?? "").trim().length > 0}>
                            <div style={d.section}>
                                <span style={d.sectionTitle}>Acceptance criteria</span>
                                <div style={d.quote}>{task()!.acceptance}</div>
                            </div>
                        </Show>

                        <Show when={(task()!.checkpoint ?? "").trim().length > 0}>
                            <div style={d.section}>
                                <span style={d.sectionTitle}>Checkpoint</span>
                                <div style={d.quote}>{task()!.checkpoint}</div>
                            </div>
                        </Show>

                        <Show when={(task()!.body ?? "").trim().length > 0}>
                            <div style={d.section}>
                                <span style={d.sectionTitle}>Description</span>
                                <For each={parseMarkdown(task()!.body ?? "")}>
                                    {(block) => {
                                        if (block.kind === "heading") {
                                            return (
                                                <div
                                                    style={{
                                                        ...d.paragraph,
                                                        "font-weight": "600",
                                                        "font-size":
                                                            block.level === 1
                                                                ? "14px"
                                                                : block.level === 2
                                                                  ? "13px"
                                                                  : "12px",
                                                        "margin-top": "4px",
                                                    }}
                                                >
                                                    {block.text}
                                                </div>
                                            )
                                        }
                                        if (block.kind === "bullet") {
                                            return <div style={d.bullet}>{`• ${block.text}`}</div>
                                        }
                                        if (block.kind === "code") {
                                            return <pre style={d.code}>{block.text}</pre>
                                        }
                                        return <div style={d.paragraph}>{block.text}</div>
                                    }}
                                </For>
                            </div>
                        </Show>

                        <div style={d.section}>
                            <span style={d.sectionTitle}>{`Dependencies (${props.dependencyTasks.length})`}</span>
                            <Show
                                when={props.dependencyTasks.length > 0}
                                fallback={<div style={d.empty}>No dependencies.</div>}
                            >
                                <div style={d.linkGrid}>
                                    <For each={props.dependencyTasks}>
                                        {(item) => (
                                            <div style={d.linkCard} onClick={() => props.onOpenTask(item.id)}>
                                                <div style={d.linkHead}>
                                                    <span style={d.chip}>{item.id}</span>
                                                    <span style={d.badge}>{item.status}</span>
                                                </div>
                                                <div style={d.linkTitle}>{item.title}</div>
                                            </div>
                                        )}
                                    </For>
                                </div>
                            </Show>
                        </div>

                        <div style={d.section}>
                            <span style={d.sectionTitle}>{`Children (${props.childTasks.length})`}</span>
                            <Show when={props.childTasks.length > 0} fallback={<div style={d.empty}>No children.</div>}>
                                <div style={d.linkGrid}>
                                    <For each={props.childTasks}>
                                        {(item) => (
                                            <div style={d.linkCard} onClick={() => props.onOpenTask(item.id)}>
                                                <div style={d.linkHead}>
                                                    <span style={d.chip}>{item.id}</span>
                                                    <span style={d.badge}>{item.status}</span>
                                                </div>
                                                <div style={d.linkTitle}>{item.title}</div>
                                            </div>
                                        )}
                                    </For>
                                </div>
                            </Show>
                        </div>

                        <div style={d.section}>
                            <span style={d.sectionTitle}>Reviews</span>
                            <Show
                                when={(task()!.reviews?.length ?? 0) > 0}
                                fallback={<div style={d.empty}>No reviews recorded.</div>}
                            >
                                <For each={task()!.reviews ?? []}>
                                    {(review) => (
                                        <div style={d.review}>
                                            <div style={d.reviewHead}>
                                                <span
                                                    style={{
                                                        ...d.badge,
                                                        color: verdictTone(review.verdict),
                                                    }}
                                                >
                                                    {review.verdict}
                                                </span>
                                                <span style={d.value}>{review.model_family}</span>
                                                <span style={d.muted}>{when(review.at)}</span>
                                            </div>
                                            <Show when={review.summary.length > 0}>
                                                <div style={d.paragraph}>{review.summary}</div>
                                            </Show>
                                            <Show when={review.findings.length > 0}>
                                                <pre style={d.code}>{review.findings}</pre>
                                            </Show>
                                        </div>
                                    )}
                                </For>
                            </Show>
                        </div>

                        <div style={d.section}>
                            <span style={d.sectionTitle}>Verification</span>
                            <Show
                                when={(task()!.verifications?.length ?? 0) > 0}
                                fallback={<div style={d.empty}>No verification recorded.</div>}
                            >
                                <For each={task()!.verifications ?? []}>
                                    {(verification) => (
                                        <div style={d.review}>
                                            <div style={d.reviewHead}>
                                                <span
                                                    style={{
                                                        ...d.badge,
                                                        color: verification.status === "PASS" ? "#98c379" : "#e06c75",
                                                    }}
                                                >
                                                    {verification.status}
                                                </span>
                                                <span style={d.muted}>{when(verification.at)}</span>
                                            </div>
                                            <Show when={verification.evidence.length > 0}>
                                                <pre style={d.code}>{verification.evidence}</pre>
                                            </Show>
                                        </div>
                                    )}
                                </For>
                            </Show>
                        </div>

                        <Show when={task()!.sync_reference}>
                            <div style={d.section}>
                                <span style={d.sectionTitle}>Remote sync</span>
                                <div style={d.value}>{task()!.sync_reference}</div>
                            </div>
                        </Show>

                        <Show when={task()!.delivery}>
                            <div style={d.section}>
                                <span style={d.sectionTitle}>Delivery</span>
                                <div style={d.value}>{deliveryView(task()!.delivery)?.summary}</div>
                                <div style={d.muted}>{deliveryView(task()!.delivery)?.bar}</div>
                                <div
                                    style={d.muted}
                                >{`${deliveryView(task()!.delivery)?.checks} · review ${deliveryView(task()!.delivery)?.review} · ${deliveryView(task()!.delivery)?.merge}`}</div>
                            </div>
                        </Show>

                        <div style={d.section}>
                            <span style={d.sectionTitle}>Activity</span>
                            <Show
                                when={(task()!.events?.length ?? 0) > 0}
                                fallback={<div style={d.empty}>No activity recorded.</div>}
                            >
                                <For each={(task()!.events ?? []).slice(-20).reverse()}>
                                    {(event) => (
                                        <div style={d.event}>
                                            <span style={d.eventKind}>{event.kind}</span>
                                            <span>{event.actor ?? "system"}</span>
                                            <span>{when(event.at)}</span>
                                            <Show when={event.data && JSON.stringify(event.data) !== "{}"}>
                                                <span>{compact(event.data)}</span>
                                            </Show>
                                        </div>
                                    )}
                                </For>
                            </Show>
                        </div>

                        <details style={d.raw}>
                            <summary>Raw task record</summary>
                            <pre style={d.code}>{JSON.stringify(task(), null, 2)}</pre>
                        </details>
                    </Show>
                </div>
            </div>
        </div>
    )
}

function parseMarkdown(text: string): MarkdownBlock[] {
    const blocks: MarkdownBlock[] = []
    let code: string[] | null = null
    for (const raw of text.split("\n")) {
        if (raw.trimStart().startsWith("```")) {
            if (code) {
                blocks.push({ kind: "code", text: code.join("\n") })
                code = null
            } else {
                code = []
            }
            continue
        }
        if (code) {
            code.push(raw)
            continue
        }
        const line = raw.trimEnd()
        if (line.trim().length === 0) continue
        const heading = /^(#{1,4})\s+(.*)$/.exec(line)
        if (heading) {
            blocks.push({ kind: "heading", level: heading[1].length, text: heading[2] })
            continue
        }
        const bullet = /^[-*]\s+(.*)$/.exec(line)
        if (bullet) {
            blocks.push({ kind: "bullet", text: bullet[1] })
            continue
        }
        blocks.push({ kind: "text", text: line })
    }
    if (code && code.length > 0) blocks.push({ kind: "code", text: code.join("\n") })
    return blocks
}

function statusTone(status: string): string {
    switch (status) {
        case "doing":
            return "#61afef"
        case "review":
            return "#c678dd"
        case "done":
            return "#98c379"
        case "blocked":
            return "#e06c75"
        case "cancelled":
            return "#777"
        default:
            return "#d19a66"
    }
}

function verdictTone(verdict: string): string {
    return verdict.startsWith("APPROVE") ? "#98c379" : verdict === "BLOCK" ? "#e06c75" : "#d19a66"
}

function when(value: string): string {
    return value.replace("T", " ").replace("Z", "")
}

function compact(value: unknown): string {
    const text = typeof value === "string" ? value : (JSON.stringify(value) ?? String(value))
    return text.length > 220 ? `${text.slice(0, 220)}…` : text
}

function message(error: unknown): string {
    if (error instanceof Error) {
        return error.message
    }
    if (typeof error === "object" && error !== null && "message" in error) {
        return String(error.message)
    }
    return String(error)
}
