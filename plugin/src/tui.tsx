/** @jsxImportSource @opentui/solid */
import { For, Show, createEffect, createSignal, onCleanup, onMount } from "solid-js"
import type { ScrollBoxRenderable } from "@opentui/core"
import { Plugin, usePlugin } from "@opencode/plugin/tui"
import type { Dialog } from "@opencode/plugin/tui/context"
import { FleetRpc } from "./rpc"
import { isFleetMissingError, isFleetUninitialized } from "./fleet-state"
import { versionLabel } from "./version-label"
import type { BoardStatus, BoardTask, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "./tui-types"
import {
    LANES,
    bar,
    deliveryBar,
    filterTasks,
    formatWhen,
    laneCounts,
    parseMarkdown,
    sparkline,
    statusTone,
    taskFlags,
    truncate,
    truncate as fit,
    type LaneId,
} from "./tui-format"
import {
    chooseFleetCommand,
    chooseTaskAction,
    maintenanceMenu,
    runTaskAction,
    rulesMenu,
    syncMenu,
    type ActionApi,
    type SelectOption,
} from "./ui-actions"
import {
    deliveryView,
    detailMeta,
    detailSectionIds,
    loopView,
    quotaView,
    statsView,
    syncView,
    TASK_DETAIL_SECTIONS,
} from "./ui-model"

const PANEL = "oc-fleet.board"
const [dialogCount, setDialogCount] = createSignal(0)
const dialogOpen = () => dialogCount() > 0

const TRACKED_DIALOG_METHODS = new Set<PropertyKey>(["alert", "confirm", "prompt", "select"])

function trackedDialogs(ui: Dialog): Dialog {
    const track = <T,>(promise: Promise<T>): Promise<T> => {
        setDialogCount((count) => count + 1)
        return promise.finally(() => setDialogCount((count) => Math.max(0, count - 1)))
    }
    const tracked = (method: (...args: unknown[]) => Promise<unknown>) => {
        return (...args: unknown[]) => track(method.apply(ui, args))
    }
    return new Proxy(ui, {
        get(target, prop, receiver) {
            const value: unknown = Reflect.get(target, prop, receiver)
            if (typeof value !== "function") return value
            const method = value as (...args: unknown[]) => unknown
            if (TRACKED_DIALOG_METHODS.has(prop)) {
                return tracked(method as (...args: unknown[]) => Promise<unknown>)
            }
            return method.bind(target)
        },
    })
}
const PAGE_SIZE = 200
const BOARD_LANES = LANES.filter((item) => item.id !== "all")

type EngineCall = (method: string, params?: Record<string, unknown>) => Promise<unknown>

async function loadAllTasks(call: EngineCall): Promise<BoardTask[]> {
    const tasks: BoardTask[] = []
    const seen = new Set<string>()
    let offset = 0
    for (;;) {
        const page = (await call("list", {
            limit: PAGE_SIZE,
            offset,
            include_archived: true,
        })) as BoardTask[]
        let fresh = 0
        for (const task of page) {
            if (seen.has(task.id)) continue
            seen.add(task.id)
            tasks.push(task)
            fresh += 1
        }
        if (page.length < PAGE_SIZE || fresh === 0) break
        offset += page.length
    }
    return tasks
}

export default Plugin.define({
    id: "oc-fleet.tui",
    async setup(ctx) {
        const location = () => ctx.location ?? ctx.data.location.default()
        const root = () => location().directory
        const rpc = () => ctx.client.rpc(FleetRpc)
        const [view, setView] = ctx.storage.store<{ mode: "popup" | "panel" }>("oc-fleet-tui-view", {
            initial: { mode: "panel" },
        })
        const popupBackground = () => {
            const theme = ctx.theme as unknown as { background?: { base?: string } }
            return theme.background?.base ?? "#101010"
        }

        const call = async (method: string, params: Record<string, unknown> = {}) => {
            const response = (await rpc().call({ root: root(), method, params }, { location: location() })) as {
                result: unknown
            }
            return response.result
        }

        const toast = (message: string, variant: "info" | "success" | "warning" | "error" = "success") => {
            ctx.ui.toast.show({ message, variant })
        }
        const dialog = trackedDialogs(ctx.ui.dialog)

        const api = (): ActionApi => ({
            root: root(),
            call,
            alert: (title, message) => dialog.alert({ title, message }),
            confirm: (title, message, options) =>
                dialog.confirm({
                    title,
                    message,
                    label: { confirm: options?.yes, cancel: options?.no },
                }),
            prompt: (title, options) => dialog.prompt({ title, ...options }),
            select: <T,>(title: string, options: readonly SelectOption<T>[], current?: T) =>
                dialog.select({ title, options, current }),
            toast,
        })

        const refresh = async (): Promise<BoardStatus | null> => {
            try {
                return (await call("status")) as BoardStatus
            } catch (error) {
                toast(message(error), "error")
                return null
            }
        }

        const ensureEngine = async () => {
            return (await rpc().ensure({ root: root() }, { location: location() })) as {
                ok: boolean
                root: string
                initialized: boolean
                version: string
                protocol: number
                restarted: boolean
            }
        }

        const showContext = async () => {
            try {
                const snapshot = (await call("context")) as { text?: string }
                await dialog.alert({
                    title: "Fleet: repository context",
                    message: snapshot.text ?? "No context.",
                })
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const openMode = (mode: "popup" | "panel") => {
            const route = ctx.ui.router.current()
            if (route.type !== "session") {
                toast("Open a session first.", "warning")
                return
            }

            if (
                !ctx.ui.panel.open(PANEL, {
                    presentation: mode === "popup" ? "fullscreen" : "panel",
                })
            ) {
                toast("The board panel is not available in this session.", "warning")
            }
        }

        const open = () => openMode(view.mode)

        const closeBoard = () => {
            ctx.ui.panel.close()
        }

        const setViewMode = (mode: "popup" | "panel") => {
            void setView((draft) => {
                draft.mode = mode
            })
        }

        const toggleView = () => {
            const next = view.mode === "popup" ? "panel" : "popup"
            setViewMode(next)
            closeBoard()
            queueMicrotask(() => openMode(next))
        }

        const openLoop = async () => {
            try {
                const loop = (await rpc().loop({ root: root() }, { location: location() })) as LoopInfo
                if (!loop.session) {
                    toast("No Fleet loop yet. Run a tick first.", "warning")
                    return
                }
                if (!ctx.ui.tabs.focus(loop.session)) {
                    ctx.ui.router.navigate({ type: "session", sessionID: loop.session })
                }
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const init = async () => {
            try {
                await call("init", {})
                toast("Fleet initialized.")
                open()
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const run = async (force = true) => {
            try {
                const route = ctx.ui.router.current()
                const parent = route.type === "session" ? route.sessionID : undefined
                const result = (await rpc().tick({ root: root(), force, parent }, { location: location() })) as {
                    started: boolean
                    reason?: string
                    session?: string
                }
                if (result.started) {
                    toast("Fleet tick started.")
                    if (result.session) {
                        ctx.ui.router.navigate({ type: "session", sessionID: result.session })
                    }
                } else {
                    toast(result.reason ?? "Nothing to do.", "warning")
                }
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const clearInbox = async (sessionID: string) => {
            if (!sessionID) {
                return
            }
            const inbox = await ctx.client.session.inbox.list({ sessionID: sessionID })
            await Promise.all(
                inbox.map((item) =>
                    ctx.client.session.inbox.cancel({
                        sessionID: sessionID,
                        inboxID: item.id,
                    }),
                ),
            )
        }

        const pause = async () => {
            try {
                const result = (await rpc().pause({ root: root() }, { location: location() })) as {
                    paused: boolean
                    session?: string
                }
                if (result.session) {
                    await clearInbox(result.session).catch((error: unknown) => {
                        console.error(`[oc-fleet] cannot clear paused loop inbox: ${message(error)}`)
                    })
                }
                toast("Fleet auto-ticks paused. Queued ticks cleared.")
                await refresh()
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const resume = async () => {
            try {
                await rpc().resume({ root: root() }, { location: location() })
                toast("Fleet auto-ticks resumed.")
                await refresh()
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const rules = async () => {
            await rulesMenu(api())
        }

        const maintenance = async () => {
            await maintenanceMenu(api())
        }

        const sync = async () => {
            await syncMenu(api())
        }

        const remember = async () => {
            const title = await dialog.prompt({
                title: "Fleet: remember a rule",
                placeholder: "Short rule name, e.g. No unnecessary heap allocations",
            })
            if (!title?.trim()) return
            const text = await dialog.prompt({
                title: "Fleet: rule",
                placeholder: "What must always be true for this repo?",
            })
            if (!text?.trim()) return
            const severity = await dialog.select({
                title: "Fleet: severity",
                options: [
                    { title: "Must", value: "must" },
                    { title: "Should", value: "should" },
                ],
            })
            if (!severity) return
            const kind = await dialog.select({
                title: "Fleet: rule kind",
                options: [
                    { title: "Requirement", value: "requirement" },
                    { title: "Policy", value: "policy" },
                    { title: "Convention", value: "convention" },
                    { title: "Prevention", value: "prevention" },
                ],
            })
            if (!kind) return
            const scope = await dialog.prompt({
                title: "Fleet: scope globs",
                placeholder: "comma-separated; blank = repo-wide",
            })
            const check = await dialog.prompt({
                title: "Fleet: optional check command",
                placeholder: "e.g. dotnet test; blank = review-only",
            })
            try {
                const result = (await call("rule_add", {
                    title: title.trim(),
                    text: text.trim(),
                    kind,
                    severity,
                    enforcement: check?.trim() ? "command" : "review",
                    check: check?.trim() ?? "",
                    scope: scope ?? "",
                    source: "user",
                })) as { id?: string }
                toast(result.id ? `${result.id} remembered.` : "Rule recorded.")
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const add = async () => {
            const title = await dialog.prompt({
                title: "Fleet: add task",
                placeholder: "Thin vertical slice",
            })
            if (!title?.trim()) {
                return
            }

            const acceptance = await dialog.prompt({
                title: "Fleet: acceptance criteria",
                placeholder: "What must be true when this is done?",
            })

            try {
                const ready = Boolean(acceptance?.trim())
                const result = (await call("add", {
                    title: title.trim(),
                    acceptance: acceptance?.trim() ?? "",
                    ready,
                })) as { id?: string; status?: string }
                toast(result.id ? `${result.id} created (${result.status ?? "backlog"}).` : "Task created.")
            } catch (error) {
                toast(message(error), "error")
            }
        }

        const task = async () => {
            let tasks: BoardTask[]
            try {
                tasks = await loadAllTasks(call)
            } catch (error) {
                toast(message(error), "error")
                return
            }
            if (tasks.length === 0) {
                toast("The board has no tasks.", "warning")
                return
            }
            const id = await dialog.select({
                title: "Fleet: select task",
                options: tasks.map((item) => ({
                    title: `${item.id}  ${item.status.padEnd(8)} ${item.title}`,
                    value: item.id,
                    description: `${item.priority} · ${item.size}/${item.risk}`,
                })),
            })
            if (!id) return
            const detail = (await call("show", { id, reviews: true })) as BoardTask
            const action = await chooseTaskAction(api(), detail)
            if (!action) return
            if (action === "show") {
                await dialog.alert({
                    title: `${detail.id} · ${detail.title}`,
                    message: readable(detail),
                })
                return
            }
            await runTaskAction(api(), detail, action)
        }

        const help = async () => {
            await dialog.alert({
                title: "Fleet: TUI help",
                message: [
                    "/fleet open          board panel",
                    "/fleet add           add backlog task",
                    "/fleet run           force a tick",
                    "/fleet loop          focus the loop session",
                    "/fleet pause/resume  pause or resume auto-ticks",
                    "/fleet task          select a task and act",
                    "/fleet rules         rules menu",
                    "/fleet maintenance   reviews and postmortems",
                    "/fleet sync          board sync plan/status/now",
                    "/fleet context       repository context",
                    "/fleet init          initialize Fleet",
                    "/fleet close         close this panel",
                    "",
                    "View: /fleet view toggles centered popup and side panel; /fleet popup or /fleet panel selects one.",
                    "Board: ↑↓ task · ←→ lane · enter open · a actions · r refresh · / filter · v view · esc close.",
                    "Detail: esc / backspace / b back · ↑↓ scroll · a actions · wheel scroll · esc at board closes.",
                    "Escape: close a dialog/prompt first, then go back from detail, then close the board.",
                    "Mouse works everywhere: click a lane, card, action, or [ back ].",
                ].join("\n"),
            })
        }

        ctx.ui.slot({
            append: "session.panel",
            render: (panel) => (
                <Show when={panel.name === PANEL}>
                    <Show
                        when={view.mode === "popup"}
                        fallback={
                            <BoardPanel
                                viewMode="panel"
                                panelFocused={panel.focused}
                                onClose={panel.close}
                                onToggleView={toggleView}
                                onHelp={() => void help()}
                            />
                        }
                    >
                        <box
                            flexGrow={1}
                            justifyContent="center"
                            alignItems="center"
                            backgroundColor={popupBackground()}
                        >
                            <BoardPanel
                                viewMode="popup"
                                panelFocused={panel.focused}
                                onClose={panel.close}
                                onToggleView={toggleView}
                                onHelp={() => void help()}
                            />
                        </box>
                    </Show>
                </Show>
            ),
        })

        ctx.keymap.layer(() => ({
            mode: "global",
            priority: 20,
            commands: [
                {
                    id: "oc-fleet.open",
                    title: "Fleet: Open board",
                    description: "Show the kanban board in a session panel",
                    group: "Fleet",
                    palette: true,
                    slash: { name: "fleet", arguments: true },
                    run: async (input) => {
                        const argument = input?.trim() ?? ""
                        if (argument.length === 0 || argument === "open" || argument === "board") {
                            open()
                            return
                        }
                        if (argument === "add") {
                            await add()
                            return
                        }
                        if (argument === "run" || argument === "tick") {
                            await run(true)
                            return
                        }
                        if (argument === "loop" || argument === "session") {
                            await openLoop()
                            return
                        }
                        if (argument === "pause" || argument === "stop") {
                            await pause()
                            return
                        }
                        if (argument === "resume") {
                            await resume()
                            return
                        }
                        if (argument === "rules") {
                            await rules()
                            return
                        }
                        if (argument === "maintenance" || argument === "reviews" || argument === "postmortems") {
                            await maintenance()
                            return
                        }
                        if (argument === "remember") {
                            await remember()
                            return
                        }
                        if (argument === "task" || argument === "tasks") {
                            await task()
                            return
                        }
                        if (argument === "init") {
                            await init()
                            return
                        }
                        if (argument === "view" || argument === "toggle") {
                            toggleView()
                            return
                        }
                        if (argument === "popup" || argument === "panel") {
                            setViewMode(argument)
                            closeBoard()
                            queueMicrotask(() => openMode(argument))
                            return
                        }
                        if (argument === "close" || argument === "hide") {
                            closeBoard()
                            return
                        }
                        if (argument === "sync") {
                            try {
                                await ensureEngine()
                                await refresh()
                                toast("Board refreshed.")
                            } catch (error) {
                                toast(message(error), "error")
                            }
                            return
                        }
                        if (argument === "boardsync") {
                            await sync()
                            return
                        }
                        if (argument === "help" || argument === "?") {
                            await help()
                            return
                        }
                        if (argument === "context" || argument === "status") {
                            await showContext()
                            return
                        }
                        toast(`Unknown fleet command: ${argument}`, "warning")
                    },
                },
                {
                    id: "oc-fleet.view",
                    title: "Fleet: Toggle board view",
                    description: "Switch between a centered popup and the side panel",
                    group: "Fleet",
                    palette: true,
                    run: toggleView,
                },
                {
                    id: "oc-fleet.add",
                    title: "Fleet: Add task",
                    group: "Fleet",
                    palette: true,
                    run: add,
                },
                {
                    id: "oc-fleet.run",
                    title: "Fleet: Run tick",
                    group: "Fleet",
                    palette: true,
                    run: () => run(true),
                },
                {
                    id: "oc-fleet.loop",
                    title: "Fleet: Open loop session",
                    group: "Fleet",
                    palette: true,
                    run: openLoop,
                },
                {
                    id: "oc-fleet.pause",
                    title: "Fleet: Pause auto ticks",
                    group: "Fleet",
                    palette: true,
                    run: pause,
                },
                {
                    id: "oc-fleet.resume",
                    title: "Fleet: Resume auto ticks",
                    group: "Fleet",
                    palette: true,
                    run: resume,
                },
                {
                    id: "oc-fleet.rules",
                    title: "Fleet: Project rules",
                    group: "Fleet",
                    palette: true,
                    run: rules,
                },
                {
                    id: "oc-fleet.maintenance",
                    title: "Fleet: Maintenance",
                    group: "Fleet",
                    palette: true,
                    run: maintenance,
                },
                {
                    id: "oc-fleet.sync",
                    title: "Fleet: Board sync",
                    group: "Fleet",
                    palette: true,
                    run: sync,
                },
                {
                    id: "oc-fleet.remember",
                    title: "Fleet: Remember a rule",
                    group: "Fleet",
                    palette: true,
                    run: remember,
                },
                {
                    id: "oc-fleet.task",
                    title: "Fleet: Task actions",
                    group: "Fleet",
                    palette: true,
                    run: task,
                },
                {
                    id: "oc-fleet.init",
                    title: "Fleet: Initialize project",
                    group: "Fleet",
                    palette: true,
                    run: init,
                },
                {
                    id: "oc-fleet.help",
                    title: "Fleet: TUI help",
                    group: "Fleet",
                    palette: true,
                    bind: "f1",
                    enabled: () => !dialogOpen(),
                    run: help,
                },
            ],
        }))
    },
})

function BoardPanel(props: {
    viewMode: "popup" | "panel"
    panelFocused: boolean
    onClose: () => void
    onToggleView: () => void
    onHelp?: () => void
}) {
    const ctx = usePlugin()
    const location = () => ctx.location ?? ctx.data.location.default()
    const root = () => location().directory
    const rpc = () => ctx.client.rpc(FleetRpc)
    const [status, setStatus] = createSignal<BoardStatus | null>(null)
    const [tasks, setTasks] = createSignal<BoardTask[]>([])
    const [detail, setDetail] = createSignal<BoardTask | null>(null)
    const [detailScroller, setDetailScroller] = createSignal<ScrollBoxRenderable | undefined>(undefined)
    const [loop, setLoop] = createSignal<LoopInfo | null>(null)
    const [loopState, setLoopState] = createSignal<LoopState | null>(null)
    const [stats, setStats] = createSignal<Stats | null>(null)
    const [quota, setQuota] = createSignal<QuotaPlan | null>(null)
    const [sync, setSync] = createSignal<SyncStatus | null>(null)
    const [lane, setLane] = createSignal<LaneId>("all")
    const [query, setQuery] = createSignal("")
    const [selectedId, setSelectedId] = createSignal<string | null>(null)
    const [detailTrail, setDetailTrail] = createSignal<BoardTask[]>([])
    const [nextOffset, setNextOffset] = createSignal(0)
    const [hasMore, setHasMore] = createSignal(false)
    const [loadingMore, setLoadingMore] = createSignal(false)
    const [loaded, setLoaded] = createSignal(false)
    const [loading, setLoading] = createSignal(false)
    const [fleetMissing, setFleetMissing] = createSignal(false)
    const [error, setError] = createSignal<string | null>(null)
    let refreshing = false
    let refreshSeq = 0

    const call = async (method: string, params: Record<string, unknown> = {}) => {
        const response = (await rpc().call({ root: root(), method, params }, { location: location() })) as {
            result: unknown
        }
        return response.result
    }

    const toast = (message: string, variant: "info" | "success" | "warning" | "error" = "success") => {
        ctx.ui.toast.show({ message, variant })
    }
    const dialog = trackedDialogs(ctx.ui.dialog)

    const api = (): ActionApi => ({
        root: root(),
        call,
        alert: (title, message) => dialog.alert({ title, message }),
        confirm: (title, message, options) =>
            dialog.confirm({
                title,
                message,
                label: { confirm: options?.yes, cancel: options?.no },
            }),
        prompt: (title, options) => dialog.prompt({ title, ...options }),
        select: <T,>(title: string, options: readonly SelectOption<T>[], current?: T) =>
            dialog.select({ title, options, current }),
        toast,
    })

    const markFleetMissing = () => {
        setFleetMissing(true)
        setLoaded(false)
        setTasks([])
        setStatus(null)
        setLoop(null)
        setError(null)
        setLoading(false)
    }

    const refresh = async (checkEngine = false, silent = false) => {
        if (refreshing) return
        if (!checkEngine && fleetMissing()) return
        refreshing = true
        const seq = ++refreshSeq
        const quiet = silent && loaded() && !fleetMissing()
        if (!quiet) {
            setLoading(true)
            setError(null)
        }
        if (checkEngine) setFleetMissing(false)

        if (checkEngine) {
            try {
                const engine = (await rpc().ensure({ root: root() }, { location: location() })) as {
                    initialized?: boolean
                }
                if (seq !== refreshSeq) {
                    refreshing = false
                    return
                }
                if (isFleetUninitialized(engine)) {
                    markFleetMissing()
                    refreshing = false
                    return
                }
            } catch (cause) {
                if (seq !== refreshSeq) {
                    refreshing = false
                    return
                }
                if (isFleetMissingError(cause)) {
                    markFleetMissing()
                    refreshing = false
                    return
                }
                setError(message(cause))
                setLoading(false)
                refreshing = false
                return
            }
        }

        const boardPromise = call("list", {
            limit: PAGE_SIZE,
            offset: 0,
            include_archived: true,
        }) as Promise<BoardTask[]>
        const statusPromise = call("status") as Promise<BoardStatus>
        const loopPromise = rpc().loop({ root: root() }, { location: location() })
        const boardDone = boardPromise
            .then((page) => {
                if (seq !== refreshSeq) return
                setTasks(page)
                setNextOffset(page.length)
                setHasMore(page.length === PAGE_SIZE)
                setLoaded(true)
                setLoading(false)
                setSelectedId((current) => {
                    if (current && page.some((task) => task.id === current)) return current
                    return filterTasks(page, lane(), query(), lane() === "archived")[0]?.id ?? null
                })
            })
            .catch((cause: unknown) => {
                if (seq !== refreshSeq) return
                if (isFleetMissingError(cause)) {
                    markFleetMissing()
                    return
                }
                setError(message(cause))
            })

        const [statusResult, loopResult] = await Promise.allSettled([statusPromise, loopPromise, boardDone])
        if (seq === refreshSeq) {
            if (fleetMissing()) {
                setLoading(false)
                refreshing = false
                return
            }
            if (statusResult.status === "fulfilled") {
                setStatus(statusResult.value)
            } else if (isFleetMissingError(statusResult.reason)) {
                markFleetMissing()
                refreshing = false
                return
            } else if (!error()) {
                setError(message(statusResult.reason))
            }
            if (loopResult.status === "fulfilled") {
                setLoop(loopResult.value as LoopInfo)
            } else if (isFleetMissingError(loopResult.reason)) {
                markFleetMissing()
                refreshing = false
                return
            }
            setLoading(false)
        }
        refreshing = false

        const optional = await Promise.allSettled([
            call("loop_status"),
            call("stats"),
            call("quota", { for_review: 2 }),
            call("sync_status"),
        ])
        if (seq !== refreshSeq || fleetMissing()) return
        if (optional[0].status === "fulfilled") setLoopState(optional[0].value as LoopState)
        if (optional[1].status === "fulfilled") setStats(optional[1].value as Stats)
        if (optional[2].status === "fulfilled") setQuota(optional[2].value as QuotaPlan)
        if (optional[3].status === "fulfilled") setSync(optional[3].value as SyncStatus)
    }

    const loadMore = async () => {
        if (loadingMore() || !hasMore()) return
        const seq = refreshSeq
        const offset = nextOffset()
        setLoadingMore(true)
        try {
            const page = (await call("list", {
                limit: PAGE_SIZE,
                offset,
                include_archived: true,
            })) as BoardTask[]
            if (seq !== refreshSeq) return
            setTasks((current) => {
                const seen = new Set(current.map((task) => task.id))
                return [...current, ...page.filter((task) => !seen.has(task.id))]
            })
            setNextOffset(offset + page.length)
            setHasMore(page.length === PAGE_SIZE)
        } catch (cause) {
            if (seq === refreshSeq) toast(message(cause), "error")
        } finally {
            setLoadingMore(false)
        }
    }

    onMount(() => {
        // Start the board immediately. `call` starts the engine if needed; the
        // explicit ensure/version check is reserved for the manual Refresh action.
        void refresh()
        const timer = setInterval(() => {
            if (!fleetMissing()) void refresh(false, true)
        }, 3000)
        onCleanup(() => clearInterval(timer))
    })

    const ensureAndRefresh = async () => {
        await refresh(true)
        if (!fleetMissing() && !error()) toast("Board refreshed.")
    }

    const tick = async () => {
        try {
            const result = (await rpc().tick(
                { root: root(), force: true, parent: currentSession() },
                { location: location() },
            )) as {
                started: boolean
                reason?: string
                session?: string
            }
            if (!result.started) {
                toast(result.reason ?? "Nothing to do.", "warning")
                return
            }
            toast("Fleet tick started.", "success")
            if (result.session) {
                if (!ctx.ui.tabs.focus(result.session)) {
                    ctx.ui.router.navigate({ type: "session", sessionID: result.session })
                }
            }
            await refresh()
        } catch (cause) {
            toast(message(cause), "error")
        }
    }

    const togglePause = async () => {
        try {
            if (status()?.paused) {
                await rpc().resume({ root: root() }, { location: location() })
                toast("Fleet auto-ticks resumed.", "success")
            } else {
                await rpc().pause({ root: root() }, { location: location() })
                toast("Fleet auto-ticks paused.", "warning")
            }
            await refresh()
        } catch (cause) {
            toast(message(cause), "error")
        }
    }

    const openTask = async (task: Pick<BoardTask, "id">) => {
        try {
            const full = (await call("show", { id: task.id, reviews: true })) as BoardTask
            const previous = detail()
            setSelectedId(full.id)
            if (!previous && detailTrail().length === 0 && BOARD_LANES.some((item) => item.id === full.status)) {
                setLane(full.status as LaneId)
            }
            if (previous && previous.id !== full.id) {
                setDetailTrail((trail) => [...trail, previous])
            }
            setDetail(full)
        } catch (cause) {
            toast(message(cause), "error")
        }
    }

    const closeDetail = () => {
        const trail = detailTrail()
        if (trail.length > 0) {
            setDetail(trail[trail.length - 1])
            setDetailTrail(trail.slice(0, -1))
            return
        }
        setDetail(null)
    }

    const actOn = async (task: BoardTask) => {
        const action = await chooseTaskAction(api(), task)
        if (!action) return
        if (action === "show") {
            await openTask(task)
            return
        }
        await runTaskAction(api(), task, action, async () => {
            await refresh()
            const exists = tasks().find((item) => item.id === task.id)
            if (exists) await openTask(exists)
            else {
                setDetail(null)
                setDetailTrail([])
            }
        })
    }

    const filter = async () => {
        const value = await dialog.prompt({
            title: "Filter tasks",
            placeholder: "id, title, owner, touch, or sync reference",
            value: query(),
        })
        if (value === undefined) return
        setQuery(value)
        const items = filterTasks(tasks(), lane(), value, lane() === "archived")
        if (!items.some((task) => task.id === selectedId())) {
            setSelectedId(items[0]?.id ?? null)
        }
    }

    const laneTasks = (id: LaneId) => filterTasks(tasks(), id, query(), id === "archived")
    const boardTask = () => {
        if (lane() !== "all") {
            const items = laneTasks(lane())
            return items.find((task) => task.id === selectedId()) ?? items[0]
        }
        return currentTask()
    }
    const focusLane = (id: LaneId) => {
        setLane(id)
        const items = laneTasks(id)
        if (items.length === 0) {
            setSelectedId(null)
            return
        }
        if (!items.some((task) => task.id === selectedId())) setSelectedId(items[0].id)
    }
    const moveLane = (delta: number) => {
        const current = lane() === "all" ? (delta > 0 ? -1 : 0) : BOARD_LANES.findIndex((item) => item.id === lane())
        const next = (current + delta + BOARD_LANES.length) % BOARD_LANES.length
        focusLane(BOARD_LANES[next].id)
    }
    const moveTask = (delta: number) => {
        if (lane() === "all") {
            const items = BOARD_LANES.filter((item) => item.id !== "archived").flatMap((item) => laneTasks(item.id))
            if (items.length === 0) return
            const current = items.findIndex((task) => task.id === selectedId())
            const next =
                current < 0 ? (delta > 0 ? 0 : items.length - 1) : (current + delta + items.length) % items.length
            const task = items[next]
            setSelectedId(task.id)
            setLane(task.status as LaneId)
            return
        }
        const laneId = lane()
        const items = laneTasks(laneId)
        if (items.length === 0) {
            moveLane(delta > 0 ? 1 : -1)
            return
        }
        const current = items.findIndex((task) => task.id === selectedId())
        const next = current < 0 ? (delta > 0 ? 0 : items.length - 1) : (current + delta + items.length) % items.length
        setSelectedId(items[next].id)
    }
    const openBoardTask = () => {
        const task = boardTask()
        if (task) void openTask(task)
    }
    const actionsBoardTask = () => {
        const task = boardTask()
        if (task) void actOn(task)
    }
    const scrollDetail = (delta: number) => {
        const scroller = detailScroller()
        if (scroller) scroller.scrollTop = Math.max(0, scroller.scrollTop + delta)
    }

    ctx.keymap.layer(() => ({
        mode: "global",
        priority: 60,
        enabled: () => props.panelFocused && !dialogOpen() && detail() !== null,
        commands: [
            {
                id: "oc-fleet.detail.back",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "escape",
                run: closeDetail,
            },
            {
                id: "oc-fleet.detail.backspace",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "backspace",
                run: closeDetail,
            },
            {
                id: "oc-fleet.detail.back-b",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "b",
                run: closeDetail,
            },
            {
                id: "oc-fleet.detail.actions",
                title: "Fleet: Task actions",
                group: "Fleet",
                bind: "a",
                run: () => {
                    const task = detail()
                    if (task) void actOn(task)
                },
            },
            {
                id: "oc-fleet.detail.up",
                title: "Fleet: Scroll task up",
                group: "Fleet",
                bind: "up",
                run: () => scrollDetail(-1),
            },
            {
                id: "oc-fleet.detail.down",
                title: "Fleet: Scroll task down",
                group: "Fleet",
                bind: "down",
                run: () => scrollDetail(1),
            },
            {
                id: "oc-fleet.detail.pageup",
                title: "Fleet: Scroll task up a page",
                group: "Fleet",
                bind: "pageup",
                run: () => scrollDetail(-8),
            },
            {
                id: "oc-fleet.detail.pagedown",
                title: "Fleet: Scroll task down a page",
                group: "Fleet",
                bind: "pagedown",
                run: () => scrollDetail(8),
            },
        ],
    }))

    ctx.keymap.layer(() => ({
        mode: "global",
        priority: 50,
        enabled: () => props.panelFocused && !dialogOpen() && detail() === null,
        commands: [
            {
                id: "oc-fleet.board.up",
                title: "Fleet: Previous task",
                group: "Fleet",
                bind: "up",
                run: () => moveTask(-1),
            },
            {
                id: "oc-fleet.board.down",
                title: "Fleet: Next task",
                group: "Fleet",
                bind: "down",
                run: () => moveTask(1),
            },
            {
                id: "oc-fleet.board.left",
                title: "Fleet: Previous lane",
                group: "Fleet",
                bind: "left",
                run: () => moveLane(-1),
            },
            {
                id: "oc-fleet.board.right",
                title: "Fleet: Next lane",
                group: "Fleet",
                bind: "right",
                run: () => moveLane(1),
            },
            {
                id: "oc-fleet.board.open",
                title: "Fleet: Open task",
                group: "Fleet",
                bind: "enter",
                run: openBoardTask,
            },
            {
                id: "oc-fleet.board.actions",
                title: "Fleet: Task actions",
                group: "Fleet",
                bind: "a",
                run: actionsBoardTask,
            },
            {
                id: "oc-fleet.board.refresh",
                title: "Fleet: Refresh board",
                group: "Fleet",
                bind: "r",
                run: () => void ensureAndRefresh(),
            },
            {
                id: "oc-fleet.board.filter",
                title: "Fleet: Filter tasks",
                group: "Fleet",
                bind: "/",
                run: () => void filter(),
            },
            {
                id: "oc-fleet.board.close",
                title: "Fleet: Close board",
                group: "Fleet",
                bind: "escape",
                run: props.onClose,
            },
            {
                id: "oc-fleet.board.view",
                title: "Fleet: Toggle board view",
                group: "Fleet",
                bind: "v",
                run: props.onToggleView,
            },
            {
                id: "oc-fleet.board.help",
                title: "Fleet: Help",
                group: "Fleet",
                bind: "?",
                run: () => props.onHelp?.(),
            },
        ],
    }))

    const counts = () => (status()?.counts ?? {}) as Record<LaneId, number>
    const laneCount = () => laneCounts(tasks())
    const visible = () => filterTasks(tasks(), "all", query(), false)
    const selectedTask = () => {
        const items = visible()
        return items.find((task) => task.id === selectedId()) ?? items[0]
    }
    const currentTask = () => selectedTask()
    const wip = () => status()?.wip
    const metrics = () => statsView(stats())
    const loopDetails = () => loopView(loop(), loopState())
    const syncDetails = () => syncView(sync() ?? undefined)
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const accent = ctx.theme.text.feedback?.info?.base ?? ctx.theme.text.base
    const errorColor = ctx.theme.text.feedback?.error?.base ?? muted
    const warningColor = ctx.theme.text.feedback?.warning?.base ?? muted
    const successColor = ctx.theme.text.feedback?.success?.base ?? muted
    const maxLane = () => Math.max(1, ...LANES.map((item) => laneCount()[item.id] ?? 0))
    const maxBlocked = () => Math.max(1, ...Object.values(stats()?.blocked_reasons ?? {}))

    const openLoop = () => {
        const sessionID = loop()?.session
        if (!sessionID) return
        if (!ctx.ui.tabs.focus(sessionID)) {
            ctx.ui.router.navigate({ type: "session", sessionID: sessionID })
        }
    }
    const currentSession = () => {
        const route = ctx.ui.router.current()
        return route.type === "session" ? String(route.sessionID) : undefined
    }
    const coordinator = () => {
        const parent = loop()?.parent
        return parent && parent !== currentSession() ? parent : undefined
    }
    const openCoordinator = () => {
        const parent = coordinator()
        if (!parent) return
        if (!ctx.ui.tabs.focus(parent)) {
            ctx.ui.router.navigate({ type: "session", sessionID: parent })
        }
    }

    const popupWidth = () => Math.max(40, Math.min(140, Number(ctx.renderer.width) - 8))
    const popupHeight = () => Math.max(14, Math.min(40, Number(ctx.renderer.height) - 6))

    return (
        <box
            flexDirection="column"
            flexGrow={props.viewMode === "panel" ? 1 : 0}
            width={props.viewMode === "popup" ? popupWidth() : undefined}
            height={props.viewMode === "popup" ? popupHeight() : undefined}
            border={props.viewMode === "popup"}
            padding={1}
            gap={1}
        >
            <box flexDirection="row" gap={2} flexWrap="wrap">
                <text fg={text} onMouseDown={props.onToggleView}>
                    Fleet board
                </text>
                <text fg={accent} onMouseDown={props.onToggleView}>{`[ view: ${props.viewMode} ]`}</text>
                <text fg={muted} onMouseDown={props.onClose}>
                    [ close ]
                </text>
                <Show when={detail()}>
                    <text fg={accent} onMouseDown={closeDetail}>
                        [ ← back ]
                    </text>
                    <text
                        fg={muted}
                        onMouseDown={() => {
                            const task = detail()
                            if (task) void actOn(task)
                        }}
                    >
                        [ actions ]
                    </text>
                </Show>
                <text fg={muted}>
                    {status()?.paused ? "PAUSED  " : ""}
                    {status()?.root ?? root()}
                </text>
            </box>

            <Show when={status() && props.viewMode === "panel"}>
                <text fg={muted}>{versionLabel(status())}</text>
            </Show>

            <Show when={fleetMissing()}>
                <box flexDirection="column" gap={1} paddingTop={1}>
                    <text fg={text}>No Fleet board in this workspace</text>
                    <text fg={muted}>{root()}</text>
                    <text fg={muted}>Fleet is not initialized here. Run /fleet init to create a board.</text>
                    <text fg={accent} onMouseDown={() => void ensureAndRefresh()}>
                        [ check again ]
                    </text>
                    <text fg={muted} onMouseDown={props.onClose}>
                        [ close ]
                    </text>
                </box>
            </Show>

            <Show when={!fleetMissing()}>
                <box flexDirection="row" gap={2} flexWrap="wrap">
                    <text fg={accent} onMouseDown={() => void tick()}>
                        [ tick ]
                    </text>
                    <text fg={muted} onMouseDown={() => void togglePause()}>
                        {status()?.paused ? "[ resume ]" : "[ pause ]"}
                    </text>
                    <Show when={loop()?.session}>
                        <text fg={muted} onMouseDown={openLoop}>
                            {`Fleet loop${loop()?.running ? " (running)" : ""}  [ open ]`}
                        </text>
                    </Show>
                    <Show when={coordinator()}>
                        <text fg={muted} onMouseDown={openCoordinator}>
                            {`${loop()?.session === currentSession() ? "Return to coordinator" : "Open coordinator"}  [ open ]`}
                        </text>
                    </Show>
                </box>

                <Show when={loading()}>
                    <text fg={muted}>loading…</text>
                </Show>

                <Show when={error()}>
                    <box flexDirection="row" gap={1}>
                        <text fg={errorColor}>{error()}</text>
                        <text fg={accent} onMouseDown={() => void ensureAndRefresh()}>
                            [ retry ]
                        </text>
                    </box>
                </Show>

                <Show when={detail()}>
                    <box flexDirection="column" gap={1} flexGrow={1} minHeight={0}>
                        <DetailView
                            task={detail() as BoardTask}
                            onOpen={(id) => void openTask({ id })}
                            onScrollRef={setDetailScroller}
                            onBack={closeDetail}
                            onActions={() => void actOn(detail() as BoardTask)}
                            onClose={props.onClose}
                            backLabel={
                                detailTrail().length > 0
                                    ? `[ ← back · ${detailTrail().length} ]`
                                    : "[ ← back to board ]"
                            }
                        />
                        <text fg={muted}>esc / backspace / b back · ↑↓ scroll · a actions · wheel scroll</text>
                    </box>
                </Show>

                <Show when={!detail()}>
                    <Show when={status() && props.viewMode === "panel"}>
                        <box flexDirection="column">
                            <text fg={text}>
                                {`WIP ${bar(wip()?.doing ?? 0, wip()?.max ?? 1, 10)} ${wip()?.doing ?? 0}/${wip()?.max ?? 0}   load ${bar(wip()?.load ?? 0, wip()?.max_load ?? 1, 10)} ${wip()?.load ?? 0}/${wip()?.max_load ?? 0} (${wip()?.mode ?? "auto"})`}
                            </text>
                            <text fg={text}>
                                {`distribution ${sparkline([counts().backlog ?? 0, counts().ready ?? 0, counts().doing ?? 0, counts().review ?? 0, counts().blocked ?? 0, counts().done ?? 0, counts().cancelled ?? 0], 8)}   ready ${counts().ready ?? 0} · review ${counts().review ?? 0} · blocked ${counts().blocked ?? 0}`}
                            </text>
                            <For each={LANES.filter((item) => item.id !== "all" && item.id !== "archived")}>
                                {(item) => (
                                    <text fg={muted}>
                                        {`  ${item.title.padEnd(9)} ${bar(laneCount()[item.id], maxLane(), 12)} ${laneCount()[item.id]}`}
                                    </text>
                                )}
                            </For>
                            <text fg={muted}>
                                {`throughput ${metrics().throughput} · cycle ${metrics().cycle} · block ${metrics().reviewBlockRate} · assumptions ${metrics().assumptions}`}
                            </text>
                            <text fg={muted}>{quotaView(quota())}</text>
                            <text fg={muted}>{syncDetails().summary}</text>
                            <text fg={muted}>{truncate(status()?.capacity?.reason ?? "capacity unknown", 100)}</text>
                            <text fg={status()?.paused ? successColor : status()?.needs_tick ? warningColor : muted}>
                                {status()?.paused
                                    ? `needs tick: suppressed (paused)${status()?.reasons?.length ? ` — ${status()?.reasons?.join("; ")}` : ""}`
                                    : `needs tick: ${status()?.needs_tick ? "yes" : "no"}${status()?.reasons?.length ? ` — ${status()?.reasons?.join("; ")}` : ""}`}
                            </text>
                            <Show when={loop() || loopState()}>
                                <text fg={muted}>
                                    {`loop ${loopDetails().phase} · ticks ${loopDetails().ticks} · next ${formatWhen(loopDetails().next)} · failures ${loopDetails().failures} · backoff ${loopDetails().backoffSeconds}s`}
                                </text>
                            </Show>
                            <Show
                                when={
                                    stats()?.blocked_reasons && Object.keys(stats()?.blocked_reasons ?? {}).length > 0
                                }
                            >
                                <text fg={muted}>blocked reasons</text>
                                <For each={Object.entries(stats()?.blocked_reasons ?? {})}>
                                    {([reason, amount]) => (
                                        <text
                                            fg={muted}
                                        >{`  ${bar(amount, maxBlocked(), 8)} ${amount}  ${truncate(reason, 80)}`}</text>
                                    )}
                                </For>
                            </Show>
                        </box>
                    </Show>

                    <Show when={status() && props.viewMode === "popup"}>
                        <text fg={text}>
                            {`WIP ${wip()?.doing ?? 0}/${wip()?.max ?? 0} · ready ${counts().ready ?? 0} · review ${counts().review ?? 0} · blocked ${counts().blocked ?? 0} · done ${counts().done ?? 0}`}
                        </text>
                    </Show>

                    <box flexDirection="row" gap={1} flexWrap="wrap">
                        <text fg={accent} onMouseDown={() => void ensureAndRefresh()}>
                            [ refresh ]
                        </text>
                        <text
                            fg={muted}
                            onMouseDown={() => {
                                const task = currentTask()
                                if (task) void actOn(task)
                            }}
                        >
                            [ actions ]
                        </text>
                        <text fg={muted} onMouseDown={() => void filter()}>
                            [ filter{query() ? `: ${truncate(query(), 24)}` : ""} ]
                        </text>
                        <text
                            fg={muted}
                            onMouseDown={() => void chooseFleetCommand(api(), currentTask(), "tui", refresh)}
                        >
                            [ fleet actions ]
                        </text>
                    </box>

                    <Show when={(status()?.delivery_pending.length ?? 0) > 0}>
                        <For each={status()?.delivery_pending ?? []}>
                            {(item) => (
                                <text fg={muted}>
                                    {`CI ${item.id} ${truncate(item.title, 42)}  ${deliveryBar(item, 8)}  review ${item.review_state ?? "?"}  ${item.mergeable ?? ""}`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <BoardColumns
                        tasks={tasks()}
                        query={query()}
                        selectedId={selectedId()}
                        focusLane={lane()}
                        onFocusLane={(id) => setLane(id)}
                        onOpen={(task) => {
                            setSelectedId(task.id)
                            setLane(task.archived_at ? "archived" : (task.status as LaneId))
                            void openTask(task)
                        }}
                    />

                    <box flexDirection="row" gap={2} flexWrap="wrap">
                        <text fg={muted}>
                            ↑↓ task · ←→ lane · enter open · a actions · r refresh · / filter · v view · esc close
                        </text>
                        <text fg={muted}>click also works · wheel scrolls · /fleet maintenance · /fleet boardsync</text>
                        <Show when={hasMore()}>
                            <text fg={accent} onMouseDown={() => void loadMore()}>
                                {loadingMore() ? "[ loading more… ]" : `[ more · ${tasks().length} loaded ]`}
                            </text>
                        </Show>
                        <text fg={muted} onMouseDown={props.onClose}>
                            [ close ]
                        </text>
                    </box>
                </Show>
            </Show>
        </box>
    )
}

function BoardColumns(props: {
    tasks: readonly BoardTask[]
    query: string
    selectedId: string | null
    focusLane: LaneId
    onFocusLane: (lane: LaneId) => void
    onOpen: (task: BoardTask) => void
}) {
    const ctx = usePlugin()
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const accent = ctx.theme.text.feedback?.info?.base ?? text
    const errorColor = ctx.theme.text.feedback?.error?.base ?? text
    const [scroller, setScroller] = createSignal<ScrollBoxRenderable | undefined>(undefined)
    const reference = (task: BoardTask) =>
        task.sync_reference ?? (task.delivery?.pull_request_number ? `PR #${task.delivery.pull_request_number}` : "")

    createEffect(() => {
        const element = scroller()
        if (!element) return
        const index = BOARD_LANES.findIndex((item) => item.id === props.focusLane)
        if (index < 0) return
        const left = index * 35
        const viewport = Number(element.width ?? 80)
        if (left < element.scrollLeft || left + 34 > element.scrollLeft + viewport) {
            element.scrollLeft = Math.max(0, left - 1)
        }
    })

    return (
        <scrollbox
            flexGrow={1}
            flexShrink={1}
            minHeight={0}
            scrollX
            scrollY
            paddingBottom={1}
            ref={(element) => setScroller(element)}
        >
            <box flexDirection="row" gap={1} alignItems="stretch">
                <For each={BOARD_LANES}>
                    {(lane) => {
                        const items = () => filterTasks(props.tasks, lane.id, props.query, lane.id === "archived")
                        const color = () => (lane.id === "archived" ? muted : statusTone(lane.id))
                        return (
                            <box
                                flexDirection="column"
                                width={34}
                                flexShrink={0}
                                border
                                borderColor={props.focusLane === lane.id ? color() : muted}
                            >
                                <box
                                    flexDirection="row"
                                    justifyContent="space-between"
                                    paddingLeft={1}
                                    paddingRight={1}
                                    onMouseDown={() => props.onFocusLane(lane.id)}
                                >
                                    <text fg={color()}>{lane.title}</text>
                                    <text fg={muted}>{items().length}</text>
                                </box>
                                <Show when={items().length === 0}>
                                    <text fg={muted}> —</text>
                                </Show>
                                <For each={items()}>
                                    {(task) => {
                                        const selected = () => props.selectedId === task.id
                                        return (
                                            <box
                                                flexDirection="column"
                                                border
                                                borderColor={selected() ? accent : muted}
                                                paddingLeft={1}
                                                paddingRight={1}
                                                onMouseDown={() => props.onOpen(task)}
                                            >
                                                <text fg={selected() ? accent : text}>
                                                    {`${task.id}  ${truncate(task.title, 24)}`}
                                                </text>
                                                <text fg={muted}>
                                                    {`P${task.priority} · ${task.size}/${task.risk}${task.owner ? ` · @${task.owner}` : ""}`}
                                                </text>
                                                <Show when={reference(task)}>
                                                    <text fg={accent}>{reference(task)}</text>
                                                </Show>
                                                <text fg={task.blocked_reason ? errorColor : muted}>
                                                    {truncate(
                                                        taskFlags(task).slice(0, 2).join(" · ") || task.status,
                                                        32,
                                                    )}
                                                </text>
                                            </box>
                                        )
                                    }}
                                </For>
                            </box>
                        )
                    }}
                </For>
            </box>
        </scrollbox>
    )
}

function DetailView(props: {
    task: BoardTask
    onOpen: (id: string) => void
    onScrollRef?: (element: ScrollBoxRenderable) => void
    onBack?: () => void
    onActions?: () => void
    onClose?: () => void
    backLabel?: string
}) {
    const ctx = usePlugin()
    const task = () => props.task
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const heading = ctx.theme.text.feedback?.info?.base ?? text
    const accent = ctx.theme.text.feedback?.info?.base ?? text
    const errorColor = ctx.theme.text.feedback?.error?.base ?? text
    const section = (id: (typeof TASK_DETAIL_SECTIONS)[number]["id"]) =>
        TASK_DETAIL_SECTIONS.find((item) => item.id === id)?.title ?? id
    const has = (id: (typeof TASK_DETAIL_SECTIONS)[number]["id"]) => detailSectionIds(task()).includes(id)
    const delivery = () => deliveryView(task().delivery)

    return (
        <box flexDirection="column" flexGrow={1} minHeight={0}>
            <scrollbox
                flexGrow={1}
                flexShrink={1}
                minHeight={0}
                height={Math.max(6, Number(ctx.renderer.height) - 14)}
                paddingRight={1}
                focusable={false}
                ref={(element) => props.onScrollRef?.(element)}
            >
                <box flexDirection="column" gap={1}>
                    <text fg={text}>{`${task().id} · ${task().title}`}</text>
                    <text fg={muted}>
                        {`${task().status} · review ${task().approvals}/${task().review_count}${task().verified ? " · verified" : ""}${task().verify_required ? " (required)" : ""}`}
                    </text>

                    <Show when={has("metadata")}>
                        <text fg={heading}>{section("metadata")}</text>
                        <For each={detailMeta(task())}>
                            {([label, value]) => <text fg={muted}>{`  ${label.toLowerCase()} ${value}`}</text>}
                        </For>
                        <text fg={muted}>{`  head ${truncate(task().head_sha ?? "—", 16)}`}</text>
                        <text fg={muted}>{`  touches ${task().touches.join(", ") || "—"}`}</text>
                        <Show when={task().parent_id}>
                            <text fg={accent} onMouseDown={() => props.onOpen(task().parent_id as string)}>
                                {`  parent ${task().parent_id} [ open ]`}
                            </text>
                        </Show>
                    </Show>

                    <Show when={has("blocked")}>
                        <text fg={heading}>{section("blocked")}</text>
                        <text fg={errorColor}>{`  ${task().blocked_reason ?? "—"}`}</text>
                    </Show>

                    <Show when={has("acceptance")}>
                        <text fg={heading}>{section("acceptance")}</text>
                        <MarkdownView text={task().acceptance} />
                    </Show>
                    <Show when={has("checkpoint")}>
                        <text fg={heading}>{section("checkpoint")}</text>
                        <MarkdownView text={task().checkpoint} />
                    </Show>
                    <Show when={has("description")}>
                        <text fg={heading}>{section("description")}</text>
                        <MarkdownView text={task().body} />
                    </Show>

                    <Show when={has("dependencies")}>
                        <text fg={heading}>{section("dependencies")}</text>
                        <For each={task().deps}>
                            {(id) => (
                                <text fg={accent} onMouseDown={() => props.onOpen(id)}>
                                    {`  ${id} [ open ]`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={has("children")}>
                        <text fg={heading}>{section("children")}</text>
                        <For each={task().children ?? []}>
                            {(child) => (
                                <text fg={accent} onMouseDown={() => props.onOpen(child.id)}>
                                    {`  ${child.id} ${truncate(child.title, 60)} · ${child.status} [ open ]`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={has("reviews")}>
                        <text fg={heading}>{section("reviews")}</text>
                        <For each={task().reviews ?? []}>
                            {(item) => (
                                <text fg={muted}>
                                    {`  ${fit(item.verdict, 18)} ${item.model_family} ${formatWhen(item.at)} · ${truncate(item.summary, 80)}`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={has("verification")}>
                        <text fg={heading}>{section("verification")}</text>
                        <For each={task().verifications ?? []}>
                            {(item) => (
                                <text fg={muted}>
                                    {`  ${item.status.padEnd(4)} ${formatWhen(item.at)} · ${truncate(item.evidence, 90)}`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={has("delivery")}>
                        <text fg={heading}>{section("delivery")}</text>
                        <text fg={muted}>{`  ${delivery()?.summary}`}</text>
                        <text fg={muted}>{`  ${delivery()?.bar}  ${delivery()?.url}`}</text>
                        <text fg={muted}>
                            {`  ${delivery()?.checks} · review ${delivery()?.review} · merge ${delivery()?.merge}`}
                        </text>
                    </Show>

                    <Show when={has("sync")}>
                        <text fg={heading}>{section("sync")}</text>
                        <text fg={muted}>{`  ${task().sync_reference ?? "—"}`}</text>
                    </Show>

                    <Show when={has("events")}>
                        <text fg={heading}>{section("events")}</text>
                        <For each={(task().events ?? []).slice(-12)}>
                            {(item) => (
                                <text
                                    fg={muted}
                                >{`  ${formatWhen(item.at)} ${item.kind}${item.actor ? ` · ${item.actor}` : ""}`}</text>
                            )}
                        </For>
                    </Show>
                </box>
            </scrollbox>
        </box>
    )
}

function MarkdownView(props: { text?: string }) {
    const ctx = usePlugin()
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const heading = ctx.theme.text.feedback?.info?.base ?? text
    return (
        <For each={parseMarkdown(props.text ?? "")}>
            {(block) => (
                <text fg={block.kind === "heading" ? heading : block.kind === "code" ? muted : text}>
                    {block.kind === "bullet"
                        ? `• ${block.text}`
                        : block.kind === "code"
                          ? `  ${block.text.replace(/\n/g, "\n  ")}`
                          : block.text}
                </text>
            )}
        </For>
    )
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

function readable(value: unknown): string {
    if (typeof value === "string") {
        return value
    }
    return JSON.stringify(value, null, 2) ?? String(value)
}
