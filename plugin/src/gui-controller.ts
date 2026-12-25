import { EMPTY_GLOSSARY_VIEW, projectGlossary, type GlossaryRow, type GlossaryView } from "./glossary-view.ts"
import { isFleetMissingError, isFleetUninitialized } from "./fleet-state.ts"
import { chooseFleetCommand, chooseTaskAction, runTaskAction, type ActionApi, type SelectOption } from "./ui-actions.ts"

import { riskToneColor, visibleText, type RiskTone } from "./tui-format.ts"
export { parseMarkdown, verdictTone, visibleText } from "./tui-format.ts"
import { loopRestartToast, type LoopRestartReply } from "./loop-restart.ts"
import { resumeNotice } from "./resume-notice.ts"
export { loopRestartToast, type LoopRestartReply } from "./loop-restart.ts"

/**
 * Map the shared semantic risk roles onto the legacy host theme tokens. The
 * theme owns the concrete colors; the fallbacks keep the standalone bundle
 * readable when a host omits a token.
 */
const GUI_RISK_COLORS: Readonly<Record<RiskTone, string>> = {
    danger: "var(--text-danger, #e06c75)",
    info: "var(--text-link, #4da3ff)",
    success: "var(--text-success, #98c379)",
    neutral: "var(--text-weak, #888)",
}

/** True when a chip value has visible text; blank chips render as empty rectangles and must be omitted. */
export function hasText(value: string | undefined | null): value is string {
    return visibleText(value) !== ""
}

export function riskColor(risk: string | undefined): string {
    return riskToneColor(risk, GUI_RISK_COLORS)
}

export type Status = {
    root: string
    counts: Record<string, number>
    wip: { doing: number; max: number; load: number; max_load: number; mode: string }
    capacity?: { reason?: string; hard_block?: boolean }
    needs_tick: boolean
    reasons: string[]
    paused?: boolean
    paused_reason?: string | null
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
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

export type Task = { id: string; title: string; status: string }

export type LoopInfo = {
    paused: boolean
    session?: string
    parent?: string
    title?: string
    running?: boolean
    ticks?: number
}

export type EngineEnsure = {
    ok: boolean
    root: string
    initialized: boolean
    version: string
    protocol: number
    restarted: boolean
}

export type Delivery = {
    url?: string
    provider?: string
    pull_request_number?: number
    base_branch?: string
    stack_parent_id?: string
    stack_order?: number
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

export type BoardTask = {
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
    quota_wait?: { role: string; stage: string; since: string; reason: string }
    integrated_at?: string
    owner?: string
    created_at?: string
    updated_at: string
    completed_at?: string
    started_at?: string
    delivery?: Delivery
    /** Free-form labels; engines without tag support omit them. */
    tags?: string[]
}

export type TaskLink = { id: string; title: string; status: string }

export type ReviewRecord = {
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

export type VerificationRecord = {
    id: number
    at: string
    status: string
    evidence: string
    session?: string
    head_sha?: string
}

export type TaskEventRecord = {
    id: number
    at: string
    kind: string
    actor?: string
    data?: unknown
}

export type TaskDetail = {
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

export type ProjectRule = {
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

export type RulesResponse = {
    count: number
    rules: ProjectRule[]
    markdown: string
}

export type GuiSession = {
    directory: string
    id: string
    server: { id: string }
    location?: unknown
}

export type ToastVariant = "default" | "success" | "error"

/**
 * GUI lane palette.
 *
 * This deliberately differs from `statusTone` in ./tui-format.ts in two lanes:
 * `ready` keeps the GUI default tone and `cancelled` uses the compact `#777`
 * literal. The TUI uses `#e5c07b` and `#777777` respectively. Both palettes
 * are pinned by tests in gui-controller.test.ts and tui-format.test.ts; do not
 * consolidate these helpers without keeping those assertions green.
 */
export function statusTone(status: string): string {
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

/**
 * GUI timestamp formatting. This matches `formatWhen` in ./tui-format.ts for
 * every present timestamp but intentionally stays value-only: the GUI always
 * has a date to render, while the TUI substitutes a dash for missing values.
 */
export function when(value: string): string {
    return value.replace("T", " ").replace("Z", "")
}

/**
 * GUI-only text helpers. `compact` bounds structured values for the event log
 * and `message` extracts text from thrown values; the TUI has no equivalent.
 */
export function compact(value: unknown): string {
    const text = typeof value === "string" ? value : (JSON.stringify(value) ?? String(value))
    return text.length > 220 ? `${text.slice(0, 220)}…` : text
}

export function message(error: unknown): string {
    if (error instanceof Error) {
        return error.message
    }
    if (typeof error === "object" && error !== null && "message" in error) {
        return String(error.message)
    }
    return String(error)
}

export function visibleTasks(tasks: readonly BoardTask[], status: string, filter: string): BoardTask[] {
    const query = filter.trim().toLowerCase()
    return tasks.filter((task) => {
        if (task.status !== status) return false
        if (query.length === 0) return true
        return `${task.id} ${task.title} ${task.owner ?? ""}`.toLowerCase().includes(query)
    })
}

export function orchestratorId(loop: LoopInfo | null, sessionId: string): string | undefined {
    const parent = loop?.parent
    return parent && parent !== sessionId ? parent : undefined
}

export function orchestratorLabel(loop: LoopInfo | null, sessionId: string, open: string, back: string): string {
    return loop?.session === sessionId ? back : open
}

export function countsLine(status: Status): string {
    const paused = status.paused ? `PAUSED${status.paused_reason ? ` · ${status.paused_reason}` : ""} · ` : ""
    const ready = status.counts.ready ?? 0
    const doing = status.counts.doing ?? 0
    const review = status.counts.review ?? 0
    const blocked = status.counts.blocked ?? 0
    const done = status.counts.done ?? 0
    return `${paused}${ready} ready · ${doing} in progress · ${review} review · ${blocked} blocked · ${done} done`
}

export function loadLine(status: Status): string {
    const load = status.wip.load ?? 0
    const maxLoad = status.wip.max_load ?? 0
    const mode = status.wip.mode ?? "auto"
    return `load ${load}/${maxLoad} (${mode}) · ${status.capacity?.reason ?? ""}`
}

export function tickLine(status: Status, loop: LoopInfo | null): string {
    const reasons = status.reasons.length ? ` · ${status.reasons.join("; ")}` : ""
    const loopText = loop?.session ? ` · loop ${loop.running ? "running" : "idle"}` : ""
    if (status.paused) {
        const pausedReason = status.paused_reason ? `: ${status.paused_reason}` : ""
        const pausedReasons = status.paused_reason ? "" : reasons
        return `needs tick: suppressed (paused${pausedReason})${pausedReasons}${loopText}`
    }
    return `needs tick: ${status.needs_tick ? "yes" : "no"}${reasons}${loopText}`
}

export function taskLinkOf(tasks: readonly BoardTask[], id: string): TaskLink {
    const known = tasks.find((item) => item.id === id)
    return { id, title: known?.title ?? id, status: known?.status ?? "unknown" }
}

export function detailTrail(
    history: readonly string[],
    current: string | null,
    tasks: readonly BoardTask[],
): TaskLink[] {
    return [...history, ...(current ? [current] : [])].map((id) => taskLinkOf(tasks, id))
}

export function detailChildTasks(detail: TaskDetail | null, tasks: readonly BoardTask[]): TaskLink[] {
    return detail?.children ?? (detail?.dependents ?? []).map((id) => taskLinkOf(tasks, id))
}

export function detailDependencyTasks(detail: TaskDetail | null, tasks: readonly BoardTask[]): TaskLink[] {
    return (detail?.deps ?? []).map((id) => taskLinkOf(tasks, id))
}

export type DetailState = {
    id: string | null
    task: TaskDetail | null
    history: string[]
    loading: boolean
    error: string | null
}

export const EMPTY_DETAIL_STATE: DetailState = {
    id: null,
    task: null,
    history: [],
    loading: false,
    error: null,
}

export type DetailPorts = {
    show(id: string): Promise<TaskDetail>
    onState(state: DetailState): void
}

export type DetailController = {
    state(): DetailState
    open(id: string): Promise<void>
    openLinked(id: string): Promise<void>
    back(): Promise<void>
    jump(id: string, index: number): Promise<void>
    refresh(): Promise<void>
    close(): void
}

export function createDetailController(ports: DetailPorts): DetailController {
    let current = EMPTY_DETAIL_STATE
    let seq = 0

    const publish = (next: DetailState) => {
        current = next
        ports.onState(next)
    }

    const load = async (id: string) => {
        const ticket = ++seq
        publish({ ...current, id, task: null, loading: true, error: null })
        try {
            const task = await ports.show(id)
            if (ticket !== seq) return
            publish({ ...current, task })
        } catch (cause) {
            if (ticket !== seq) return
            publish({ ...current, error: message(cause) })
        } finally {
            if (ticket === seq) publish({ ...current, loading: false })
        }
    }

    return {
        state: () => current,
        async open(id) {
            publish({ ...current, history: [] })
            await load(id)
        },
        async openLinked(id) {
            if (id === current.id) return
            const history = current.id ? [...current.history, current.id] : current.history
            publish({ ...current, history })
            await load(id)
        },
        async back() {
            if (current.history.length === 0) return
            const target = current.history[current.history.length - 1]
            publish({ ...current, history: current.history.slice(0, -1) })
            await load(target)
        },
        async jump(id, index) {
            if (id === current.id) return
            publish({ ...current, history: current.history.slice(0, index) })
            await load(id)
        },
        async refresh() {
            if (!current.id) return
            await load(current.id)
        },
        close() {
            seq += 1
            publish(EMPTY_DETAIL_STATE)
        },
    }
}

/** Why the board on screen is the last good snapshot instead of a fresh one. */
export type StaleSnapshot = {
    reason: string
    /** Epoch milliseconds of the last successful refresh. */
    since: number
    /** Structured log event that records each failed attempt. */
    logRef: string
}

/** Log event a stale banner points to so the failure can be looked up. */
export const STALE_LOG_REF = "plugin.engine.rpc_failed"

/** Human text for the stale indicator, e.g. "stale 42s: engine busy with deliver (see plugin.engine.rpc_failed)". */
export function staleLine(stale: StaleSnapshot, now: number): string {
    const seconds = Math.max(0, Math.round((now - stale.since) / 1_000))
    const age = seconds >= 120 ? `${Math.round(seconds / 60)}m` : `${seconds}s`
    return `stale ${age}: ${stale.reason} (see ${stale.logRef})`
}

export type RefreshState = {
    refreshing(): boolean
    loaded(): boolean
    fleetMissing(): boolean
    setRefreshing(value: boolean): void
    setError(value: string | null): void
    setFleetMissing(value: boolean): void
    setLoadingStage(value: string): void
    setTasks(value: BoardTask[]): void
    setLoaded(value: boolean): void
    setStatus(value: Status | null): void
    setLoop(value: LoopInfo | null): void
    setStale(value: StaleSnapshot | null): void
}

export type RefreshPorts = {
    defaultRoot(): string
    call(method: string, root: string, params: Record<string, unknown>): Promise<{ result: unknown }>
    loop(root: string): Promise<LoopInfo>
    t(key: string): string
    log(root: string, event: string, data: Record<string, unknown>): void
    now(): number
    error(text: string): void
}

export type RefreshOptions = {
    root?: string
    ensureEngine?: boolean
    silent?: boolean
}

export type RefreshController = {
    refresh(options?: RefreshOptions): Promise<void>
}

export function createRefreshController(state: RefreshState, ports: RefreshPorts): RefreshController {
    let refreshSeq = 0
    let lastGoodAt: number | null = null

    const markFleetMissing = () => {
        state.setStale(null)
        state.setFleetMissing(true)
        state.setLoaded(false)
        state.setTasks([])
        state.setStatus(null)
        state.setLoop(null)
        state.setError(null)
        state.setLoadingStage("")
        state.setRefreshing(false)
    }

    const refresh = async (options: RefreshOptions = {}) => {
        const root = options.root ?? ports.defaultRoot()
        const ensureEngine = options.ensureEngine ?? false
        const silent = options.silent ?? false
        if (silent && (state.fleetMissing() || state.refreshing() || !state.loaded())) return
        const ticket = ++refreshSeq
        const quiet = silent && state.loaded() && !state.fleetMissing()
        const started = ports.now()
        let refreshError: string | null = null
        let rows: number | undefined
        const trigger = quiet ? "timer" : ensureEngine ? "manual" : "session"
        if (!quiet) {
            state.setRefreshing(true)
            state.setError(null)
            if (ensureEngine) state.setFleetMissing(false)
        }
        ports.log(root, "gui_refresh_start", { trigger, ensure: ensureEngine })
        try {
            if (!quiet) {
                state.setLoadingStage(ensureEngine ? ports.t("board.loadingEngine") : ports.t("board.loadingBoard"))
            }
            if (ensureEngine) {
                const ensureStarted = ports.now()
                ports.log(root, "ensure_start", { method: "ensure" })
                try {
                    const response = await ports.call("ensure", root, {})
                    const engine = response.result as EngineEnsure | undefined
                    if (!engine) {
                        throw new Error("engine ensure returned no result")
                    }
                    if (ticket !== refreshSeq) return
                    if (isFleetUninitialized(engine)) {
                        ports.log(root, "ensure_end", {
                            method: "ensure",
                            ok: true,
                            initialized: false,
                            duration_ms: ports.now() - ensureStarted,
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
                    ports.log(root, "ensure_end", {
                        method: "ensure",
                        ok: true,
                        initialized: true,
                        duration_ms: ports.now() - ensureStarted,
                        version: engine.version,
                        protocol: engine.protocol,
                        restarted: engine.restarted,
                    })
                } catch (cause) {
                    ports.log(root, "ensure_end", {
                        method: "ensure",
                        ok: false,
                        duration_ms: ports.now() - ensureStarted,
                        error: message(cause),
                    })
                    if (isFleetMissingError(cause)) {
                        markFleetMissing()
                        return
                    }
                    throw cause
                }
            }
            if (!quiet) state.setLoadingStage(ports.t("board.loadingBoard"))
            const boardPromise = ports.call("board_tasks", root, {})
            const statusPromise = ports.call("status", root, {})
            const loopPromise = ports.loop(root)
            const boardDone = boardPromise
                .then((taskResponse) => {
                    if (ticket === refreshSeq) {
                        const taskRows = taskResponse.result as BoardTask[]
                        rows = taskRows.length
                        state.setTasks(taskRows)
                        state.setLoaded(true)
                        ports.log(root, "board_loaded", {
                            rows,
                            duration_ms: ports.now() - started,
                        })
                        if (!quiet) state.setLoadingStage(ports.t("board.loadingLoop"))
                    }
                    return taskResponse
                })
                .catch((cause: unknown) => {
                    if (ticket === refreshSeq && isFleetMissingError(cause)) {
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
            if (ticket !== refreshSeq || state.fleetMissing()) return
            if (boardResult.status === "rejected") throw boardResult.reason
            if (statusResult.status === "fulfilled") {
                state.setStatus(statusResult.value.result as Status)
            }
            if (loopResult.status === "fulfilled") {
                state.setLoop(loopResult.value)
                ports.log(root, "loop_loaded", {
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
            lastGoodAt = ports.now()
            state.setStale(null)
        } catch (cause) {
            refreshError = message(cause)
            if (ticket === refreshSeq) {
                if (quiet) {
                    ports.error(`[oc-fleet] background refresh failed: ${message(cause)}`)
                }
                if (state.loaded() && lastGoodAt !== null) {
                    // Keep the last good snapshot on screen and say how old it is;
                    // the next successful refresh clears the indicator by itself.
                    state.setError(null)
                    state.setStale({ reason: message(cause), since: lastGoodAt, logRef: STALE_LOG_REF })
                } else if (!quiet) {
                    state.setError(message(cause))
                }
            }
        } finally {
            if (!quiet && ticket === refreshSeq) {
                state.setRefreshing(false)
                state.setLoadingStage("")
            }
            ports.log(root, "gui_refresh_end", {
                trigger,
                ok: refreshError === null,
                fleet_missing: state.fleetMissing(),
                error: refreshError ?? undefined,
                rows,
                duration_ms: ports.now() - started,
            })
        }
    }

    return { refresh }
}

/** The side panel tab id the Fleet board uses. */
export const BOARD_TAB_ID = "board"

/**
 * Whether a workspace has an initialized Fleet board. "unknown" means the
 * plugin could not tell, for example because the engine bridge failed; callers
 * keep the board available instead of treating the workspace as empty.
 */
export type BoardPresence = "present" | "absent" | "unknown"

/** Query and write ports for the Fleet board's side tab. */
export type BoardTabPorts<S> = {
    boardPresence(directory: string): Promise<BoardPresence>
    /** This plugin's tab ids stored in the session's side strip. */
    storedTabs(session: S): readonly string[]
    closeTab(session: S): void
}

export type BoardTabRef<S> = {
    session: S
    directory: string
}

/** Map an engine ensure result to a board presence read model. */
export function boardPresenceOf(result: unknown): BoardPresence {
    if (typeof result !== "object" || result === null) return "unknown"
    const initialized = (result as { initialized?: unknown }).initialized
    if (initialized === true) return "present"
    if (initialized === false) return "absent"
    return "unknown"
}

async function readBoardPresence<S>(directory: string, ports: BoardTabPorts<S>): Promise<BoardPresence> {
    try {
        return await ports.boardPresence(directory)
    } catch {
        return "unknown"
    }
}

/**
 * Remove this plugin's stored board tab from a session.
 *
 * A stored board tab makes the side region show the Fleet board where the
 * native review pane belongs. Only remove it once the workspace is known to
 * have no board.
 */
export function removeStaleBoardTab<S>(session: S, ports: BoardTabPorts<S>): void {
    if (!ports.storedTabs(session).includes(BOARD_TAB_ID)) return
    ports.closeTab(session)
}

/** Clear stale board tabs from sessions whose workspaces have no board. */
export async function clearStaleBoardTabs<S>(refs: readonly BoardTabRef<S>[], ports: BoardTabPorts<S>): Promise<void> {
    for (const ref of refs) {
        const presence = await readBoardPresence(ref.directory, ports)
        if (presence === "absent") removeStaleBoardTab(ref.session, ports)
    }
}

export type SetupDialogs = {
    alert(options: { title: string; description: string }): Promise<void>
    prompt(options: {
        title: string
        placeholder?: string
        description?: string
        value?: string
    }): Promise<string | undefined>
}

export type SetupBridge = {
    call(input: { root: string; method: string; params: Record<string, unknown> }): Promise<unknown>
    tick(input: { root: string; force: boolean; parent: string }): Promise<unknown>
    pause(input: { root: string }): Promise<unknown>
    resume(input: { root: string }): Promise<unknown>
    loop(input: { root: string }): Promise<unknown>
    restartLoop(input: { root: string; parent: string }): Promise<unknown>
}

export type SetupPorts = BoardTabPorts<GuiSession> & {
    session(): GuiSession | undefined
    t(key: string): string
    toast(description: string, variant: ToastVariant): void
    dialogs: SetupDialogs
    bridge: SetupBridge
    openTab(server: string, id: string): void
    viewMode(): "side" | "popup"
    setViewMode(mode: "side" | "popup"): void
    openPopup(session: GuiSession): void
    openSide(session: GuiSession): void
    /**
     * Whether the shell tab strip has a tab for the session. Layouts such as
     * Inbox route a session without a shell tab; the host keys the side region
     * by tab and silently drops side-region writes for those sessions.
     */
    hasShellTab(session: GuiSession): boolean
}

export type SetupController = {
    open(): void
    switchView(current?: GuiSession): void
    run(): Promise<void>
    openLoop(): Promise<void>
    pause(): Promise<void>
    resume(): Promise<void>
    restartLoop(): Promise<void>
    add(): Promise<void>
    context(): Promise<void>
}

export function createSetupController(ports: SetupPorts): SetupController {
    const alertNoSession = () =>
        void ports.dialogs.alert({ title: ports.t("title"), description: ports.t("board.noSession") })

    /**
     * Open the board unless the workspace is known to have none. Some shell
     * layouts route a session without a window tab, and a stored board tab
     * there makes the side region show the Fleet board instead of the native
     * review pane. A known-empty workspace gets a notice and no side tab.
     *
     * The host keys the side region by shell tab and drops side-region writes
     * for a routed session that has no tab (Inbox layout), so those sessions
     * get the layout-independent popup instead of a silent no-op.
     */
    const show = async (current: GuiSession, mode: "side" | "popup") => {
        const presence = await readBoardPresence(current.directory, ports)
        if (presence === "absent") {
            removeStaleBoardTab(current, ports)
            ports.toast(ports.t("board.notInitializedDetail"), "default")
            return
        }
        if (mode === "popup" || !ports.hasShellTab(current)) ports.openPopup(current)
        else ports.openSide(current)
    }

    return {
        open() {
            const current = ports.session()
            if (!current) return alertNoSession()
            void show(current, ports.viewMode())
        },
        switchView(current = ports.session()) {
            if (!current) return alertNoSession()
            const next = ports.viewMode() === "side" ? "popup" : "side"
            void (async () => {
                const presence = await readBoardPresence(current.directory, ports)
                if (presence === "absent") {
                    removeStaleBoardTab(current, ports)
                    ports.toast(ports.t("board.notInitializedDetail"), "default")
                    return
                }
                if (next === "side" && !ports.hasShellTab(current)) {
                    // A session without a shell tab has no side region the host
                    // can show, so keep the popup preference instead of storing
                    // a view the layout cannot honor.
                    ports.openPopup(current)
                    ports.toast(ports.t("board.popupLayout"), "default")
                    return
                }
                ports.setViewMode(next)
                if (next === "popup") ports.openPopup(current)
                else ports.openSide(current)
                ports.toast(
                    next === "popup" ? "Fleet board opens as a popup." : "Fleet board opens in the side panel.",
                    "default",
                )
            })()
        },
        async run() {
            const current = ports.session()
            if (!current) return
            try {
                const result = (await ports.bridge.tick({
                    root: current.directory,
                    force: true,
                    parent: current.id,
                })) as { started: boolean; reason?: string }
                ports.toast(
                    result.started ? "Fleet tick started." : (result.reason ?? "Nothing to do."),
                    result.started ? "success" : "default",
                )
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async openLoop() {
            const current = ports.session()
            if (!current) return alertNoSession()
            try {
                const loop = (await ports.bridge.loop({ root: current.directory })) as LoopInfo
                if (!loop.session) {
                    ports.toast("No Fleet loop yet. Run a tick first.", "default")
                    return
                }
                ports.openTab(current.server.id, loop.session)
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async pause() {
            const current = ports.session()
            if (!current) return
            try {
                await ports.bridge.pause({ root: current.directory })
                ports.toast("Auto ticks paused.", "success")
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async resume() {
            const current = ports.session()
            if (!current) return
            try {
                const notice = resumeNotice(
                    await ports.bridge.resume({ root: current.directory }),
                    "Auto ticks resumed.",
                )
                ports.toast(notice.message, notice.variant === "warning" ? "default" : notice.variant)
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async restartLoop() {
            const current = ports.session()
            if (!current) return
            try {
                const reply = (await ports.bridge.restartLoop({
                    root: current.directory,
                    parent: current.id,
                })) as LoopRestartReply
                const toast = loopRestartToast(reply)
                ports.toast(toast.text, toast.variant)
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async add() {
            const current = ports.session()
            if (!current) return
            const title = await ports.dialogs.prompt({
                title: ports.t("board.add"),
                placeholder: "Thin vertical slice",
            })
            if (!title) return
            const acceptance = await ports.dialogs.prompt({
                title: "Acceptance criteria",
                placeholder: "What must be true when this is done?",
            })
            try {
                const response = (await ports.bridge.call({
                    root: current.directory,
                    method: "add",
                    params: {
                        title,
                        acceptance: acceptance ?? "",
                        ready: Boolean(acceptance),
                    },
                })) as { result: Task }
                ports.toast(`${response.result.id} created.`, "success")
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
        async context() {
            const current = ports.session()
            if (!current) return alertNoSession()
            try {
                const response = (await ports.bridge.call({
                    root: current.directory,
                    method: "context",
                    params: {},
                })) as { result: { text?: string } }
                await ports.dialogs.alert({
                    title: ports.t("command.context"),
                    description: response.result.text ?? "No context.",
                })
            } catch (error) {
                ports.toast(message(error), "error")
            }
        },
    }
}

export type RulesState = {
    open: boolean
    rules: ProjectRule[]
    loading: boolean
    error: string | null
}

export const EMPTY_RULES_STATE: RulesState = {
    open: false,
    rules: [],
    loading: false,
    error: null,
}

export type GlossaryState = {
    open: boolean
    loading: boolean
    view: GlossaryView
}

export const EMPTY_GLOSSARY_STATE: GlossaryState = Object.freeze({
    open: false,
    loading: false,
    view: EMPTY_GLOSSARY_VIEW,
})

export type GlossaryPorts = {
    /** The engine query port; the controller only ever calls the glossary list query. */
    call(method: string, params: Record<string, unknown>): Promise<{ result: unknown }>
    onState(state: GlossaryState): void
}

export type GlossaryController = {
    state(): GlossaryState
    open(): void
    close(): void
    refresh(): Promise<void>
}

/** Read-only glossary view: loads active terms and projects them into the display model. */
export function createGlossaryController(ports: GlossaryPorts): GlossaryController {
    let current = EMPTY_GLOSSARY_STATE

    const publish = (next: GlossaryState) => {
        current = next
        ports.onState(next)
    }

    const refresh = async () => {
        publish({ ...current, loading: true })
        let view: GlossaryView
        try {
            const response = (await ports.call("glossary", {})) as { result: { terms?: readonly GlossaryRow[] } }
            view = projectGlossary(response.result.terms)
        } catch (cause) {
            view = projectGlossary(undefined, message(cause))
        }
        publish({ ...current, view, loading: false })
    }

    return {
        state: () => current,
        open() {
            publish({ ...current, open: true })
            void refresh()
        },
        close() {
            publish({ ...current, open: false })
        },
        refresh,
    }
}

export type RulesDialogs = {
    prompt(options: {
        title: string
        placeholder?: string
        description?: string
        value?: string
    }): Promise<string | undefined>
    select<T>(options: { title: string; options: readonly SelectOption<T>[]; current?: T }): Promise<T | undefined>
    confirm(options: {
        title: string
        description?: string
        confirm?: string
        cancel?: string
        danger?: boolean
    }): Promise<boolean | undefined>
}

export type RulesPorts = {
    call(method: string, params: Record<string, unknown>): Promise<{ result: unknown }>
    dialogs: RulesDialogs
    toast(description: string, variant: ToastVariant): void
    onState(state: RulesState): void
}

export type RulesController = {
    state(): RulesState
    open(): void
    close(): void
    refresh(): Promise<void>
    add(): Promise<void>
    archive(rule: ProjectRule): Promise<void>
}

export function createRulesController(ports: RulesPorts): RulesController {
    let current = EMPTY_RULES_STATE

    const publish = (next: RulesState) => {
        current = next
        ports.onState(next)
    }

    const refresh = async () => {
        publish({ ...current, loading: true, error: null })
        try {
            const response = (await ports.call("rules", { include_inactive: false })) as { result: RulesResponse }
            publish({ ...current, rules: response.result.rules ?? [] })
        } catch (cause) {
            publish({ ...current, error: message(cause) })
        } finally {
            publish({ ...current, loading: false })
        }
    }

    return {
        state: () => current,
        open() {
            publish({ ...current, open: true })
            void refresh()
        },
        close() {
            publish({ ...current, open: false })
        },
        refresh,
        async add() {
            const title = await ports.dialogs.prompt({
                title: "New project rule",
                placeholder: "Short name, e.g. no unnecessary heap allocations",
            })
            if (!title?.trim()) return
            const text = await ports.dialogs.prompt({
                title: "Rule requirement",
                placeholder: "What must future work do or avoid?",
            })
            if (!text?.trim()) return
            const severity = await ports.dialogs.select({
                title: "Severity",
                options: [
                    { title: "Must", value: "must" },
                    { title: "Should", value: "should" },
                ],
            })
            if (!severity) return
            const kind = await ports.dialogs.select({
                title: "Rule kind",
                options: [
                    { title: "Requirement", value: "requirement" },
                    { title: "Policy", value: "policy" },
                    { title: "Convention", value: "convention" },
                    { title: "Prevention", value: "prevention" },
                ],
            })
            if (!kind) return
            const scope = await ports.dialogs.prompt({
                title: "Scope globs",
                placeholder: "Comma-separated paths; blank = repo-wide",
            })
            const check = await ports.dialogs.prompt({
                title: "Optional check command",
                placeholder: "Automated command that enforces this rule",
            })
            try {
                const response = (await ports.call("rule_add", {
                    title: title.trim(),
                    text: text.trim(),
                    severity,
                    kind,
                    scope: scope ?? "",
                    check: check?.trim() || undefined,
                    enforcement: check?.trim() ? "command" : "review",
                    source: "user",
                })) as { result: ProjectRule }
                ports.toast(`${response.result.id} remembered.`, "success")
                await refresh()
            } catch (cause) {
                ports.toast(message(cause), "error")
            }
        },
        async archive(rule) {
            const confirmed = await ports.dialogs.confirm({
                title: `Archive ${rule.id}?`,
                description: rule.title,
                confirm: "Archive",
                danger: true,
            })
            if (!confirmed) return
            try {
                await ports.call("rule_archive", { id: rule.id })
                await refresh()
                ports.toast(`${rule.id} archived.`, "success")
            } catch (cause) {
                ports.toast(message(cause), "error")
            }
        },
    }
}

export type ActionPorts = {
    root: string
    call(method: string, params?: Record<string, unknown>): Promise<{ result: unknown }>
    alert(title: string, message: string): Promise<void>
    confirm(title: string, message: string, options?: { yes?: string; no?: string }): Promise<boolean | undefined>
    prompt(
        title: string,
        options?: { description?: string; placeholder?: string; value?: string },
    ): Promise<string | undefined>
    select<T>(title: string, options: readonly SelectOption<T>[], current?: T): Promise<T | undefined>
    toast(text: string, variant: ToastVariant): void
}

export function createActionApi(ports: ActionPorts): ActionApi {
    return {
        root: ports.root,
        call: async (method, params = {}) => (await ports.call(method, params)).result,
        alert: (title, text) => ports.alert(title, text),
        confirm: (title, text, options) =>
            ports.confirm(title, text, {
                yes: options?.yes,
                no: options?.no,
            }),
        prompt: (title, options) =>
            ports.prompt(title, {
                description: options?.description,
                placeholder: options?.placeholder,
                value: options?.value,
            }),
        select: <T>(title: string, options: readonly SelectOption<T>[], current?: T) =>
            ports.select(title, options, current),
        toast: (text, variant = "info") =>
            ports.toast(text, variant === "error" || variant === "success" ? variant : "default"),
    }
}

export type BoardActionsDialogs = {
    alert(options: { title: string; description: string }): Promise<void>
    confirm(options: {
        title: string
        description: string
        confirm?: string
        cancel?: string
    }): Promise<boolean | undefined>
    prompt(options: {
        title: string
        description?: string
        placeholder?: string
        value?: string
    }): Promise<string | undefined>
    select<T>(options: { title: string; options: readonly SelectOption<T>[]; current?: T }): Promise<T | undefined>
}

export type BoardActionsPorts = {
    root(): string
    sessionId(): string
    paused(): boolean
    setBusy(value: boolean): void
    setFilter(value: string): void
    call(method: string, params: Record<string, unknown>): Promise<{ result: unknown }>
    bridge: {
        tick(input: { root: string; force: boolean; parent: string }): Promise<unknown>
        pause(input: { root: string }): Promise<unknown>
        resume(input: { root: string }): Promise<unknown>
        restartLoop(input: { root: string; expectedSession?: string; parent: string }): Promise<unknown>
    }
    /** Live loop session the board last read; the restart compares against it. */
    loopSession(): string | undefined
    dialogs: BoardActionsDialogs
    toast(description: string, variant: ToastVariant): void
    t(key: string): string
    refresh(): Promise<void>
    detail: {
        task(): TaskDetail | null
        id(): string | null
        open(id: string): Promise<void>
        refresh(): Promise<void>
    }
}

export type BoardActionsController = {
    run(): Promise<void>
    togglePause(): Promise<void>
    restartLoop(): Promise<void>
    add(): Promise<void>
    search(): Promise<void>
    task(preset?: string): Promise<void>
    fleetActions(): Promise<void>
}

export function createBoardActionsController(ports: BoardActionsPorts): BoardActionsController {
    const api = (): ActionApi =>
        createActionApi({
            root: ports.root(),
            call: ports.call,
            alert: async (title, text) => await ports.dialogs.alert({ title, description: text }),
            confirm: async (title, text, options) =>
                await ports.dialogs.confirm({
                    title,
                    description: text,
                    confirm: options?.yes,
                    cancel: options?.no,
                }),
            prompt: async (title, options) =>
                await ports.dialogs.prompt({
                    title,
                    description: options?.description,
                    placeholder: options?.placeholder,
                    value: options?.value,
                }),
            select: async <T>(title: string, options: readonly SelectOption<T>[], current?: T) =>
                await ports.dialogs.select({ title, options, current }),
            toast: (text, variant) => ports.toast(text, variant),
        })

    const reloadAfterAction = async () => {
        await ports.refresh()
        if (ports.detail.id()) await ports.detail.refresh()
    }

    return {
        async run() {
            ports.setBusy(true)
            try {
                const result = (await ports.bridge.tick({
                    root: ports.root(),
                    force: true,
                    parent: ports.sessionId(),
                })) as { started: boolean; reason?: string }
                ports.toast(
                    result.started ? "Fleet tick started." : (result.reason ?? "Nothing to do."),
                    result.started ? "success" : "default",
                )
                await ports.refresh()
            } catch (cause) {
                ports.toast(message(cause), "error")
            } finally {
                ports.setBusy(false)
            }
        },
        async togglePause() {
            ports.setBusy(true)
            try {
                if (ports.paused()) {
                    const notice = resumeNotice(
                        await ports.bridge.resume({ root: ports.root() }),
                        "Auto ticks resumed.",
                    )
                    ports.toast(notice.message, notice.variant === "warning" ? "default" : notice.variant)
                } else {
                    await ports.bridge.pause({ root: ports.root() })
                    ports.toast("Auto ticks paused.", "success")
                }
                await ports.refresh()
            } catch (cause) {
                ports.toast(message(cause), "error")
            } finally {
                ports.setBusy(false)
            }
        },
        async restartLoop() {
            ports.setBusy(true)
            try {
                const expected = ports.loopSession()
                const reply = (await ports.bridge.restartLoop({
                    root: ports.root(),
                    ...(expected ? { expectedSession: expected } : {}),
                    parent: ports.sessionId(),
                })) as LoopRestartReply
                const toast = loopRestartToast(reply)
                ports.toast(toast.text, toast.variant)
                await ports.refresh()
            } catch (cause) {
                ports.toast(message(cause), "error")
            } finally {
                ports.setBusy(false)
            }
        },
        async add() {
            const title = await ports.dialogs.prompt({
                title: ports.t("board.add"),
                placeholder: "Thin vertical slice",
            })
            if (!title) return
            const acceptance = await ports.dialogs.prompt({
                title: "Acceptance criteria",
                placeholder: "What must be true when this is done?",
            })
            try {
                const response = (await ports.call("add", {
                    title,
                    acceptance: acceptance ?? "",
                    ready: Boolean(acceptance),
                })) as { result: Task }
                ports.toast(`${response.result.id} created.`, "success")
                await ports.refresh()
            } catch (cause) {
                ports.toast(message(cause), "error")
            }
        },
        async search() {
            const query = await ports.dialogs.prompt({
                title: ports.t("board.search"),
                placeholder: "id, title, or owner",
            })
            if (query !== undefined) ports.setFilter(query)
        },
        async task(preset) {
            let id = preset
            if (!id) {
                let tasks: Task[]
                try {
                    tasks = (await ports.call("list", { include_archived: true })).result as Task[]
                } catch (cause) {
                    ports.toast(message(cause), "error")
                    return
                }
                if (tasks.length === 0) {
                    ports.toast(ports.t("board.empty"), "default")
                    return
                }
                id =
                    (await ports.dialogs.select({
                        title: "Fleet: select task",
                        options: tasks.map((item) => ({
                            title: `${item.id}  ${item.status}  ${item.title}`,
                            value: item.id,
                        })),
                    })) ?? undefined
            }
            if (!id) return
            try {
                const detail = (await ports.call("show", { id, reviews: true })).result as TaskDetail
                const action = await chooseTaskAction(api(), detail)
                if (!action) return
                if (action === "show") {
                    await ports.detail.open(id)
                    return
                }
                await runTaskAction(api(), detail, action, reloadAfterAction)
            } catch (cause) {
                ports.toast(message(cause), "error")
            }
        },
        async fleetActions() {
            try {
                const current =
                    ports.detail.task() ??
                    (ports.detail.id()
                        ? ((await ports.call("show", { id: ports.detail.id(), reviews: true })).result as TaskDetail)
                        : undefined)
                await chooseFleetCommand(api(), current, "gui", reloadAfterAction)
            } catch (cause) {
                ports.toast(message(cause), "error")
            }
        },
    }
}
