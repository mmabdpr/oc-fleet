import { projectGlossary, type GlossaryRow, type GlossaryView } from "./glossary-view.ts"
import { isFleetMissingError, isFleetUninitialized } from "./fleet-state.ts"
import { FORCE_TICK_PROMPT, TICK_PROMPT, redactSessionIds } from "./loop-session.ts"
import { loopRestartToast, type LoopRestartReply, type RestartToastVariant } from "./loop-restart.ts"
import { resumeNotice } from "./resume-notice.ts"
import { publicText } from "./public-copy.ts"
import {
    effectiveTags,
    NO_TAG_FILTERS,
    filterTasks,
    LANES,
    withLaneTags,
    type LaneId,
    type TagFilters,
} from "./tui-format.ts"
import {
    columnSort,
    orderByTopology,
    sortTasks,
    topologicalRank,
    topologicalSortActive,
    type AttachmentTask,
    type ColumnSorts,
} from "./ui-model.ts"
import type { BoardStatus, BoardTask, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "./tui-types.ts"
import { glossaryLines } from "./tui-view.ts"
import type { ActionApi, SelectOption } from "./ui-actions.ts"
import { chooseTaskAction, maintenanceMenu, rulesMenu, runTaskAction, syncMenu } from "./ui-actions.ts"

export const PAGE_SIZE = 200
export const PANEL = "oc-fleet.board"
export const BOARD_LANES = LANES.filter((item) => item.id !== "all")

export type ToastVariant = "info" | "success" | "warning" | "error"
export type Toast = (message: string, variant?: ToastVariant) => void
export type EngineCall = (method: string, params?: Record<string, unknown>) => Promise<unknown>
export type ViewMode = "popup" | "panel"
export type TickResult = { started: boolean; reason?: string; session?: string }
export type PauseResult = { paused: boolean; session?: string }
export type EnsureResult = { initialized?: boolean }
export type RestartLoopInput = { expectedSession?: string; parent?: string }

const RESTART_VARIANTS: Readonly<Record<RestartToastVariant, ToastVariant>> = {
    default: "info",
    success: "success",
    error: "error",
}

/**
 * Run the loop restart command and report the outcome as a toast. Shared by
 * the slash command and the board action so both show the same result text.
 */
async function restartAndReport(
    restart: (input: RestartLoopInput) => Promise<unknown>,
    input: RestartLoopInput,
    toast: Toast,
): Promise<void> {
    try {
        const reply = (await restart(input)) as LoopRestartReply
        const result = loopRestartToast(reply)
        toast(result.text, RESTART_VARIANTS[result.variant])
    } catch {
        const failed = loopRestartToast({ action: "failed" })
        toast(failed.text, RESTART_VARIANTS[failed.variant])
    }
}

const PUBLIC_ERROR_FALLBACK = "Check the Fleet log for details."
const TICK_NOT_STARTED = "tick was not started"

function publicError(error: unknown): string {
    return publicText(message(error), PUBLIC_ERROR_FALLBACK)
}

export type DialogPort = {
    alert(options: { title: string; message: string }): Promise<void>
    confirm(options: {
        title: string
        message: string
        label?: { confirm?: string; cancel?: string }
    }): Promise<boolean | undefined>
    prompt(options: {
        title: string
        description?: string
        placeholder?: string
        value?: string
    }): Promise<string | undefined>
    select<Value>(options: {
        title: string
        options: readonly SelectOption<Value>[]
        current?: Value
    }): Promise<Value | undefined>
}

export type DialogTracker = {
    isOpen(): boolean
    wrap(port: DialogPort): DialogPort
}

/** Count dialogs as open until their promise settles so keybindings can defer to them. */
export function createDialogTracker(onChange?: (open: boolean) => void): DialogTracker {
    let count = 0
    const change = (delta: number) => {
        count = Math.max(0, count + delta)
        onChange?.(count > 0)
    }
    const track = async <T>(action: () => Promise<T>): Promise<T> => {
        change(1)
        try {
            return await action()
        } finally {
            change(-1)
        }
    }
    return {
        isOpen: () => count > 0,
        wrap: (port) => ({
            alert: (options) => track(() => port.alert(options)),
            confirm: (options) => track(() => port.confirm(options)),
            prompt: (options) => track(() => port.prompt(options)),
            select: (options) => track(() => port.select(options)),
        }),
    }
}

export function createActionApi(ports: {
    root(): string
    call: EngineCall
    dialog: DialogPort
    toast: Toast
}): ActionApi {
    return {
        root: ports.root(),
        call: ports.call,
        alert: (title, message) => ports.dialog.alert({ title, message }),
        confirm: (title, message, options) =>
            ports.dialog.confirm({
                title,
                message,
                label: { confirm: options?.yes, cancel: options?.no },
            }),
        prompt: (title, options) => ports.dialog.prompt({ title, ...options }),
        select: <T>(title: string, options: readonly SelectOption<T>[], current?: T) =>
            ports.dialog.select({ title, options, current }),
        toast: ports.toast,
    }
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

export function readable(value: unknown): string {
    if (typeof value === "string") {
        return value
    }
    return JSON.stringify(value, null, 2) ?? String(value)
}

export { referenceFor } from "./tui-view.ts"

export async function loadAllTasks(call: EngineCall, pageSize = PAGE_SIZE): Promise<BoardTask[]> {
    const tasks: BoardTask[] = []
    const seen = new Set<string>()
    let offset = 0
    for (;;) {
        const page = (await call("list", {
            limit: pageSize,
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
        if (page.length < pageSize || fresh === 0) break
        offset += page.length
    }
    return tasks
}

const GLOSSARY_WIDTH = 72

export const HELP_TEXT = [
    "/fleet open          board panel",
    "/fleet add           add backlog task",
    "/fleet run           force a tick",
    "/fleet loop          focus the Fleet loop",
    "/fleet pause/resume  pause or resume auto-ticks",
    "/fleet restart-loop  replace the Fleet loop",
    "/fleet task          select a task and act",
    "/fleet rules         rules menu",
    "/fleet glossary      project glossary terms and aliases to avoid",
    "/fleet maintenance   reviews and postmortems",
    "/fleet sync          board sync plan/status/now (alias: boardsync)",
    "/fleet refresh       refresh the board and status",
    "/fleet context       workspace context",
    "/fleet init          initialize Fleet",
    "/fleet close         close this panel",
    "",
    "View: /fleet view toggles centered popup and side panel; /fleet popup or /fleet panel selects one.",
    "Board: ↑↓ task · ←→ lane · enter open · a actions · r refresh/check again · / filter · v view · esc close.",
    "Board controls: t tick · p pause/resume · s sort · d direction · y link sorts · l loop · c orchestrator.",
    "Detail: esc / backspace / b back · ↑↓ scroll · a actions · [ ] select attachment · u add · o open · x remove · wheel scroll.",
    "Escape: close a dialog/prompt first, then go back from detail, then close the board.",
    "Mouse works everywhere: click a lane, card, action, or [ back ].",
].join("\n")

export type FleetArgument =
    | { kind: "open" }
    | { kind: "add" }
    | { kind: "run" }
    | { kind: "loop" }
    | { kind: "pause" }
    | { kind: "resume" }
    | { kind: "restart-loop" }
    | { kind: "rules" }
    | { kind: "glossary" }
    | { kind: "maintenance" }
    | { kind: "remember" }
    | { kind: "task" }
    | { kind: "init" }
    | { kind: "toggle-view" }
    | { kind: "view-mode"; mode: ViewMode }
    | { kind: "close" }
    | { kind: "refresh" }
    | { kind: "board-sync" }
    | { kind: "help" }
    | { kind: "context" }
    | { kind: "unknown"; argument: string }

/** Map the raw `/fleet` argument to a single intent without touching the host. */
export function routeFleetArgument(input?: string): FleetArgument {
    const argument = input?.trim() ?? ""
    switch (argument) {
        case "":
        case "open":
        case "board":
            return { kind: "open" }
        case "add":
            return { kind: "add" }
        case "run":
        case "tick":
            return { kind: "run" }
        case "loop":
        case "session":
            return { kind: "loop" }
        case "pause":
        case "stop":
            return { kind: "pause" }
        case "resume":
            return { kind: "resume" }
        case "restart-loop":
        case "restart":
            return { kind: "restart-loop" }
        case "rules":
            return { kind: "rules" }
        case "glossary":
            return { kind: "glossary" }
        case "maintenance":
        case "reviews":
        case "postmortems":
            return { kind: "maintenance" }
        case "remember":
            return { kind: "remember" }
        case "task":
        case "tasks":
            return { kind: "task" }
        case "init":
            return { kind: "init" }
        case "view":
        case "toggle":
            return { kind: "toggle-view" }
        case "popup":
        case "panel":
            return { kind: "view-mode", mode: argument }
        case "close":
        case "hide":
            return { kind: "close" }
        case "sync":
        case "boardsync":
            return { kind: "board-sync" }
        case "refresh":
            return { kind: "refresh" }
        case "help":
        case "?":
            return { kind: "help" }
        case "context":
        case "status":
            return { kind: "context" }
        default:
            return { kind: "unknown", argument }
    }
}

export type FleetArgumentHandlers = {
    open(): void | Promise<void>
    add(): void | Promise<void>
    run(): void | Promise<void>
    loop(): void | Promise<void>
    pause(): void | Promise<void>
    resume(): void | Promise<void>
    restartLoop(): void | Promise<void>
    rules(): void | Promise<void>
    glossary(): void | Promise<void>
    maintenance(): void | Promise<void>
    remember(): void | Promise<void>
    task(): void | Promise<void>
    init(): void | Promise<void>
    toggleView(): void | Promise<void>
    selectViewMode(mode: ViewMode): void | Promise<void>
    close(): void | Promise<void>
    refresh(): void | Promise<void>
    boardSync(): void | Promise<void>
    help(): void | Promise<void>
    context(): void | Promise<void>
    unknown(argument: string): void | Promise<void>
}

export async function runFleetArgument(input: string | undefined, handlers: FleetArgumentHandlers): Promise<void> {
    const command = routeFleetArgument(input)
    switch (command.kind) {
        case "open":
            return handlers.open()
        case "add":
            return handlers.add()
        case "run":
            return handlers.run()
        case "loop":
            return handlers.loop()
        case "pause":
            return handlers.pause()
        case "resume":
            return handlers.resume()
        case "restart-loop":
            return handlers.restartLoop()
        case "rules":
            return handlers.rules()
        case "glossary":
            return handlers.glossary()
        case "maintenance":
            return handlers.maintenance()
        case "remember":
            return handlers.remember()
        case "task":
            return handlers.task()
        case "init":
            return handlers.init()
        case "toggle-view":
            return handlers.toggleView()
        case "view-mode":
            return handlers.selectViewMode(command.mode)
        case "close":
            return handlers.close()
        case "refresh":
            return handlers.refresh()
        case "board-sync":
            return handlers.boardSync()
        case "help":
            return handlers.help()
        case "context":
            return handlers.context()
        case "unknown":
            return handlers.unknown(command.argument)
    }
}

export type FleetActionPorts = {
    root(): string
    viewMode(): ViewMode
    setViewMode(mode: ViewMode): void
    routeIsSession(): boolean
    openPanel(mode: ViewMode): boolean
    closePanel(): void
    dialog: DialogPort
    toast: Toast
    logError(message: string): void
    currentSession(): string | undefined
    focusSession(sessionID: string): boolean
    navigateSession(sessionID: string): void
    call: EngineCall
    initDirect(): Promise<unknown>
    ensure(): Promise<EnsureResult>
    loop(): Promise<LoopInfo>
    tick(input: { force: boolean; parent?: string }): Promise<TickResult>
    pause(): Promise<PauseResult>
    resume(): Promise<unknown>
    restartLoop(input: RestartLoopInput): Promise<unknown>
    inboxList(sessionID: string): Promise<Array<{ id: string; text?: string }>>
    inboxCancel(sessionID: string, inboxID: string): Promise<unknown>
}

export type FleetActions = {
    open(): void
    closeBoard(): void
    toggleView(): void
    selectViewMode(mode: ViewMode): void
    openLoop(): Promise<void>
    init(): Promise<void>
    run(): Promise<void>
    pause(): Promise<void>
    resume(): Promise<void>
    restartLoop(): Promise<void>
    rules(): Promise<void>
    maintenance(): Promise<void>
    sync(): Promise<void>
    remember(): Promise<void>
    add(): Promise<void>
    task(): Promise<void>
    help(): Promise<void>
    showContext(): Promise<void>
    handleArgument(input?: string): Promise<void>
}

/** The `/fleet` command surface, with every host effect pushed through a narrow port. */
export function createFleetActions(ports: FleetActionPorts): FleetActions {
    const api = () => createActionApi({ root: ports.root, call: ports.call, dialog: ports.dialog, toast: ports.toast })

    const openMode = (mode: ViewMode) => {
        if (!ports.routeIsSession()) {
            ports.toast("Open a session first.", "warning")
            return
        }
        if (!ports.openPanel(mode)) {
            ports.toast("The board panel is not available in this session.", "warning")
        }
    }
    const open = () => openMode(ports.viewMode())
    const closeBoard = () => ports.closePanel()
    const selectViewMode = (mode: ViewMode) => {
        ports.setViewMode(mode)
        closeBoard()
        queueMicrotask(() => openMode(mode))
    }
    const toggleView = () => selectViewMode(ports.viewMode() === "popup" ? "panel" : "popup")

    const refreshStatus = async (): Promise<BoardStatus | null> => {
        try {
            return (await ports.call("status")) as BoardStatus
        } catch (error) {
            ports.toast(publicError(error), "error")
            return null
        }
    }

    const showContext = async () => {
        try {
            const snapshot = (await ports.call("context")) as { text?: string }
            await ports.dialog.alert({
                title: "Fleet: workspace context",
                message: snapshot.text ?? "No context.",
            })
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const openLoop = async () => {
        try {
            const loop = await ports.loop()
            if (!loop.session) {
                ports.toast("No Fleet loop yet. Run a tick first.", "warning")
                return
            }
            if (!ports.focusSession(loop.session)) {
                ports.navigateSession(loop.session)
            }
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const init = async () => {
        const session = ports.routeIsSession()
        try {
            if (session) {
                await ports.call("init", {})
            } else {
                await ports.initDirect()
            }
            ports.toast("Fleet initialized.")
            if (session) {
                open()
            }
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const run = async () => {
        try {
            const parent = ports.currentSession()
            const result = await ports.tick({ force: true, parent })
            if (result.started) {
                ports.toast("tick started")
                if (result.session) {
                    ports.navigateSession(result.session)
                }
            } else {
                ports.toast(publicText(result.reason, TICK_NOT_STARTED), "warning")
            }
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const clearInbox = async (sessionID: string): Promise<number> => {
        const inbox = await ports.inboxList(sessionID)
        const ticks = inbox.filter((item) => {
            const text = item.text?.trim()
            return text === TICK_PROMPT || text === FORCE_TICK_PROMPT
        })
        await Promise.all(ticks.map((item) => ports.inboxCancel(sessionID, item.id)))
        return ticks.length
    }

    const pause = async () => {
        try {
            const result = await ports.pause()
            let cleared = 0
            const session = result.session
            if (session) {
                cleared = await clearInbox(session).catch((error: unknown) => {
                    ports.logError(
                        `[oc-fleet] cannot clear paused loop inbox: ${redactSessionIds(message(error), session)}`,
                    )
                    return 0
                })
            }
            ports.toast(cleared > 0 ? "Fleet auto-ticks paused. Queued ticks cleared." : "Fleet auto-ticks paused.")
            await refreshStatus()
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const resume = async () => {
        try {
            const notice = resumeNotice(await ports.resume(), "Fleet auto-ticks resumed.")
            ports.toast(notice.message, notice.variant)
            await refreshStatus()
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const restartLoop = async () => {
        const expectedSession = await ports
            .loop()
            .then((info) => info.session)
            .catch(() => undefined)
        await restartAndReport(
            ports.restartLoop,
            { ...(expectedSession ? { expectedSession } : {}), parent: ports.currentSession() },
            ports.toast,
        )
        await refreshStatus()
    }

    const rules = async () => {
        await rulesMenu(api())
    }

    const glossary = async () => {
        // Read-only: only the list query runs; no term is added, changed, or archived here.
        let view: GlossaryView
        try {
            const data = (await ports.call("glossary", {})) as { terms?: readonly GlossaryRow[] }
            view = projectGlossary(data.terms)
        } catch (error) {
            view = projectGlossary(undefined, publicError(error))
        }
        await api().alert("Project glossary", glossaryLines(view, GLOSSARY_WIDTH).join("\n"))
    }

    const maintenance = async () => {
        await maintenanceMenu(api())
    }

    const sync = async () => {
        // Board sync is also reachable from the palette before the board has
        // ever been opened, so make sure the engine is running first.
        try {
            await ports.ensure()
        } catch (error) {
            ports.toast(publicError(error), "error")
            return
        }
        await syncMenu(api())
    }

    const remember = async () => {
        const title = await ports.dialog.prompt({
            title: "Fleet: remember a rule",
            placeholder: "Short rule name, e.g. No unnecessary heap allocations",
        })
        if (!title?.trim()) return
        const text = await ports.dialog.prompt({
            title: "Fleet: rule",
            placeholder: "What must always be true for this repo?",
        })
        if (!text?.trim()) return
        const severity = await ports.dialog.select({
            title: "Fleet: severity",
            options: [
                { title: "Must", value: "must" },
                { title: "Should", value: "should" },
            ],
        })
        if (!severity) return
        const kind = await ports.dialog.select({
            title: "Fleet: rule kind",
            options: [
                { title: "Requirement", value: "requirement" },
                { title: "Policy", value: "policy" },
                { title: "Convention", value: "convention" },
                { title: "Prevention", value: "prevention" },
            ],
        })
        if (!kind) return
        const scope = await ports.dialog.prompt({
            title: "Fleet: scope globs",
            placeholder: "comma-separated; blank = repo-wide",
        })
        const check = await ports.dialog.prompt({
            title: "Fleet: optional check command",
            placeholder: "e.g. dotnet test; blank = review-only",
        })
        try {
            const result = (await ports.call("rule_add", {
                title: title.trim(),
                text: text.trim(),
                kind,
                severity,
                enforcement: check?.trim() ? "command" : "review",
                check: check?.trim() ?? "",
                scope: scope ?? "",
                source: "user",
            })) as { id?: string }
            ports.toast(result.id ? `${result.id} remembered.` : "Rule recorded.")
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const add = async () => {
        const title = await ports.dialog.prompt({
            title: "Fleet: add task",
            placeholder: "Thin vertical slice",
        })
        if (!title?.trim()) {
            return
        }

        const acceptance = await ports.dialog.prompt({
            title: "Fleet: acceptance criteria",
            placeholder: "What must be true when this is done?",
        })

        try {
            const ready = Boolean(acceptance?.trim())
            const result = (await ports.call("add", {
                title: title.trim(),
                acceptance: acceptance?.trim() ?? "",
                ready,
            })) as { id?: string; status?: string }
            ports.toast(result.id ? `${result.id} created (${result.status ?? "backlog"}).` : "Task created.")
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const task = async () => {
        let tasks: BoardTask[]
        try {
            tasks = await loadAllTasks(ports.call)
        } catch (error) {
            ports.toast(publicError(error), "error")
            return
        }
        if (tasks.length === 0) {
            ports.toast("The board has no tasks.", "warning")
            return
        }
        const id = await ports.dialog.select({
            title: "Fleet: select task",
            options: tasks.map((item) => ({
                title: `${item.id}  ${item.status.padEnd(8)} ${item.title}`,
                value: item.id,
                description: `${item.priority} · ${item.size}/${item.risk}`,
            })),
        })
        if (!id) return
        const detail = (await ports.call("show", { id, reviews: true })) as BoardTask
        const action = await chooseTaskAction(api(), detail)
        if (!action) return
        if (action === "show") {
            await ports.dialog.alert({
                title: `${detail.id} · ${detail.title}`,
                message: readable(detail),
            })
            return
        }
        await runTaskAction(api(), detail, action)
    }

    const help = async () => {
        await ports.dialog.alert({
            title: "Fleet: TUI help",
            message: HELP_TEXT,
        })
    }

    const refreshCommand = async () => {
        try {
            await ports.ensure()
            await refreshStatus()
            ports.toast("Board refreshed.")
        } catch (error) {
            ports.toast(publicError(error), "error")
        }
    }

    const handleArgument = async (input?: string) => {
        await runFleetArgument(input, {
            open,
            add,
            run,
            loop: openLoop,
            pause,
            resume,
            restartLoop,
            rules,
            glossary,
            maintenance,
            remember,
            task,
            init,
            toggleView,
            selectViewMode,
            close: closeBoard,
            refresh: refreshCommand,
            boardSync: sync,
            help,
            context: showContext,
            unknown: (argument) => ports.toast(`Unknown fleet command: ${argument}`, "warning"),
        })
    }

    return {
        open,
        closeBoard,
        toggleView,
        selectViewMode,
        openLoop,
        init,
        run,
        pause,
        resume,
        restartLoop,
        rules,
        maintenance,
        sync,
        remember,
        add,
        task,
        help,
        showContext,
        handleArgument,
    }
}

export type BoardState = {
    status: BoardStatus | null
    tasks: BoardTask[]
    detail: (BoardTask & AttachmentTask) | null
    trail: BoardTask[]
    lane: LaneId
    query: string
    tagFilters: TagFilters
    selectedId: string | null
    loaded: boolean
    loading: boolean
    fleetMissing: boolean
    error: string | null
    loop: LoopInfo | null
    loopState: LoopState | null
    stats: Stats | null
    quota: QuotaPlan | null
    sync: SyncStatus | null
}

export function initialBoardState(): BoardState {
    return {
        status: null,
        tasks: [],
        detail: null,
        trail: [],
        lane: "all",
        query: "",
        tagFilters: NO_TAG_FILTERS,
        selectedId: null,
        loaded: false,
        loading: false,
        fleetMissing: false,
        error: null,
        loop: null,
        loopState: null,
        stats: null,
        quota: null,
        sync: null,
    }
}

export type BoardPorts = {
    call: EngineCall
    ensure(): Promise<EnsureResult>
    loop(): Promise<LoopInfo>
    tick(input: { force: boolean; parent?: string }): Promise<TickResult>
    pause(): Promise<PauseResult>
    resume(): Promise<unknown>
    restartLoop(input: RestartLoopInput): Promise<unknown>
    toast: Toast
    focusSession(sessionID: string): boolean
    navigateSession(sessionID: string): void
    currentSession(): string | undefined
    sorts?: () => ColumnSorts
}

export type BoardController = {
    state(): BoardState
    subscribe(listener: (state: BoardState) => void): () => void
    refresh(checkEngine?: boolean, silent?: boolean): Promise<void>
    ensureAndRefresh(): Promise<void>
    tick(): Promise<void>
    togglePause(): Promise<void>
    restartLoop(): Promise<void>
    openTask(task: Pick<BoardTask, "id">): Promise<void>
    openFromColumn(task: BoardTask): Promise<void>
    closeDetail(): void
    forgetDetail(): void
    focusLane(id: LaneId): void
    setLane(id: LaneId): void
    moveLane(delta: number): void
    moveTask(delta: number): void
    selectTask(id: string | null): void
    applyFilter(value: string): void
    applyBoardTags(tags: readonly string[]): void
    applyLaneTags(lane: LaneId, tags: readonly string[]): void
    boardTask(): BoardTask | undefined
    currentTask(): BoardTask | undefined
    openLoop(): void
    orchestrator(): string | undefined
    openOrchestrator(): void
    currentSession(): string | undefined
}

export function visibleTasks(
    tasks: readonly BoardTask[],
    query: string,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): BoardTask[] {
    if (!sorts) return filterTasks(tasks, "all", query, false, effectiveTags(tags, "all"))
    const rank = topologicalSortActive(sorts) ? topologicalRank(tasks) : undefined
    return BOARD_LANES.filter((item) => item.id !== "archived").flatMap((item) =>
        laneTasksFor(tasks, item.id, query, sorts, tags, rank),
    )
}

export function laneTasksFor(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    sorts?: ColumnSorts,
    tags?: TagFilters,
    rank?: ReadonlyMap<string, number>,
): BoardTask[] {
    const sort = columnSort(sorts, lane)
    const matched = filterTasks(tasks, lane, query, lane === "archived", effectiveTags(tags, lane))
    if (sort?.key === "topological") return orderByTopology(matched, rank ?? topologicalRank(tasks))
    return sortTasks(matched, sort)
}

export function currentTaskFor(
    tasks: readonly BoardTask[],
    query: string,
    selectedId: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): BoardTask | undefined {
    const items = visibleTasks(tasks, query, sorts, tags)
    return items.find((task) => task.id === selectedId) ?? items[0]
}

export function selectedTaskFor(
    tasks: readonly BoardTask[],
    query: string,
    selectedId: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): BoardTask | undefined {
    return currentTaskFor(tasks, query, selectedId, sorts, tags)
}

export function boardTaskFor(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    selectedId: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): BoardTask | undefined {
    if (lane !== "all") {
        const items = laneTasksFor(tasks, lane, query, sorts, tags)
        return items.find((task) => task.id === selectedId) ?? items[0]
    }
    return currentTaskFor(tasks, query, selectedId, sorts, tags)
}

/** The selection a board reload keeps when it still exists, else the first filtered task. */
export function nextSelectedAfterRefresh(
    page: readonly BoardTask[],
    lane: LaneId,
    query: string,
    current: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): string | null {
    if (current && page.some((task) => task.id === current)) return current
    const items = lane === "all" ? visibleTasks(page, query, sorts, tags) : laneTasksFor(page, lane, query, sorts, tags)
    return items[0]?.id ?? null
}

export function focusLaneState(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    selectedId: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): { lane: LaneId; selectedId: string | null } {
    const items = laneTasksFor(tasks, lane, query, sorts, tags)
    if (items.length === 0) {
        return { lane, selectedId: null }
    }
    if (!items.some((task) => task.id === selectedId)) {
        return { lane, selectedId: items[0].id }
    }
    return { lane, selectedId }
}

export function moveLaneTarget(lane: LaneId, delta: number): LaneId {
    const current = lane === "all" ? (delta > 0 ? -1 : 0) : BOARD_LANES.findIndex((item) => item.id === lane)
    const next = (current + delta + BOARD_LANES.length) % BOARD_LANES.length
    return BOARD_LANES[next].id
}

export function moveTaskTarget(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    selectedId: string | null,
    delta: number,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): { lane: LaneId; selectedId: string | null } | null {
    if (lane === "all") {
        const rank = sorts && topologicalSortActive(sorts) ? topologicalRank(tasks) : undefined
        const items = BOARD_LANES.filter((item) => item.id !== "archived").flatMap((item) =>
            laneTasksFor(tasks, item.id, query, sorts, tags, rank),
        )
        if (items.length === 0) return null
        const current = items.findIndex((task) => task.id === selectedId)
        const next = current < 0 ? (delta > 0 ? 0 : items.length - 1) : (current + delta + items.length) % items.length
        const task = items[next]
        return { lane: task.status as LaneId, selectedId: task.id }
    }
    const items = laneTasksFor(tasks, lane, query, sorts, tags)
    if (items.length === 0) {
        return focusLaneState(tasks, moveLaneTarget(lane, delta > 0 ? 1 : -1), query, selectedId, sorts, tags)
    }
    const current = items.findIndex((task) => task.id === selectedId)
    const next = current < 0 ? (delta > 0 ? 0 : items.length - 1) : (current + delta + items.length) % items.length
    return { lane, selectedId: items[next].id }
}

export function openedTaskState(
    current: { lane: LaneId; selectedId: string | null; detail: BoardTask | null; trail: BoardTask[] },
    full: BoardTask,
): { lane: LaneId; selectedId: string; detail: BoardTask; trail: BoardTask[] } {
    const previous = current.detail
    const trail = previous && previous.id !== full.id ? [...current.trail, previous] : current.trail
    const lane =
        !previous && current.trail.length === 0 && BOARD_LANES.some((item) => item.id === full.status)
            ? (full.status as LaneId)
            : current.lane
    return { lane, selectedId: full.id, detail: full, trail }
}

export function detailBackState(trail: BoardTask[]): { detail: BoardTask | null; trail: BoardTask[] } {
    if (trail.length > 0) {
        return { detail: trail[trail.length - 1], trail: trail.slice(0, -1) }
    }
    return { detail: null, trail }
}

export function filteredSelection(
    tasks: readonly BoardTask[],
    lane: LaneId,
    query: string,
    selectedId: string | null,
    sorts?: ColumnSorts,
    tags?: TagFilters,
): string | null {
    const items =
        lane === "all" ? visibleTasks(tasks, query, sorts, tags) : laneTasksFor(tasks, lane, query, sorts, tags)
    if (items.some((task) => task.id === selectedId)) return selectedId
    return items[0]?.id ?? null
}

export function orchestratorFor(loop: LoopInfo | null, currentSession: string | undefined): string | undefined {
    const parent = loop?.parent
    return parent && parent !== currentSession ? parent : undefined
}

/** Own the board data and every transition; the JSX shell only renders its snapshots. */
export function createBoardController(ports: BoardPorts): BoardController {
    let state = initialBoardState()
    const activeSorts = (): ColumnSorts => ports.sorts?.() ?? {}
    const listeners = new Set<(state: BoardState) => void>()
    const commit = (patch: Partial<BoardState>) => {
        state = { ...state, ...patch }
        for (const listener of listeners) listener(state)
    }
    let refreshing = false
    let refreshSeq = 0

    const markFleetMissing = () => {
        commit({
            fleetMissing: true,
            loaded: false,
            tasks: [],
            status: null,
            loop: null,
            error: null,
            loading: false,
        })
    }

    const refresh = async (checkEngine = false, silent = false): Promise<void> => {
        if (refreshing) return
        if (!checkEngine && state.fleetMissing) return
        refreshing = true
        const seq = ++refreshSeq
        const quiet = silent && state.loaded && !state.fleetMissing
        if (!quiet) {
            commit({ loading: true, error: null })
        }
        if (checkEngine) commit({ fleetMissing: false })

        if (checkEngine) {
            try {
                const engine = await ports.ensure()
                if (isFleetUninitialized(engine)) {
                    markFleetMissing()
                    refreshing = false
                    return
                }
            } catch (cause) {
                if (isFleetMissingError(cause)) {
                    markFleetMissing()
                    refreshing = false
                    return
                }
                commit({ error: publicError(cause), loading: false })
                refreshing = false
                return
            }
        }

        // Every lane projects from the complete board, not the first page of
        // the engine listing: high-priority work can sit beyond the first page.
        const boardPromise = loadAllTasks(ports.call)
        const statusPromise = ports.call("status") as Promise<BoardStatus>
        const loopPromise = ports.loop()
        const boardDone = boardPromise
            .then((tasks) => {
                commit({
                    tasks,
                    loaded: true,
                    loading: false,
                    selectedId: nextSelectedAfterRefresh(
                        tasks,
                        state.lane,
                        state.query,
                        state.selectedId,
                        activeSorts(),
                        state.tagFilters,
                    ),
                })
            })
            .catch((cause: unknown) => {
                if (isFleetMissingError(cause)) {
                    markFleetMissing()
                    return
                }
                commit({ error: publicError(cause) })
            })

        const [statusResult, loopResult] = await Promise.allSettled([statusPromise, loopPromise, boardDone])
        if (state.fleetMissing) {
            commit({ loading: false })
            refreshing = false
            return
        }
        if (statusResult.status === "fulfilled") {
            commit({ status: statusResult.value })
        } else if (isFleetMissingError(statusResult.reason)) {
            markFleetMissing()
            refreshing = false
            return
        } else if (!state.error) {
            commit({ error: publicError(statusResult.reason) })
        }
        if (loopResult.status === "fulfilled") {
            commit({ loop: loopResult.value })
        } else if (isFleetMissingError(loopResult.reason)) {
            markFleetMissing()
            refreshing = false
            return
        }
        commit({ loading: false })
        refreshing = false

        const optional = await Promise.allSettled([
            ports.call("loop_status"),
            ports.call("stats"),
            ports.call("quota", { for_review: 2 }),
            ports.call("sync_status"),
        ])
        if (seq !== refreshSeq) return
        if (optional[0].status === "fulfilled") commit({ loopState: optional[0].value as LoopState })
        if (optional[1].status === "fulfilled") commit({ stats: optional[1].value as Stats })
        if (optional[2].status === "fulfilled") commit({ quota: optional[2].value as QuotaPlan })
        if (optional[3].status === "fulfilled") commit({ sync: optional[3].value as SyncStatus })
    }

    const ensureAndRefresh = async () => {
        await refresh(true)
        if (!state.fleetMissing && !state.error) ports.toast("Board refreshed.")
    }

    const tick = async () => {
        try {
            const result = await ports.tick({ force: true, parent: ports.currentSession() })
            if (!result.started) {
                ports.toast(publicText(result.reason, TICK_NOT_STARTED), "warning")
                return
            }
            ports.toast("tick started", "success")
            if (result.session) {
                if (!ports.focusSession(result.session)) {
                    ports.navigateSession(result.session)
                }
            }
            await refresh()
        } catch (cause) {
            ports.toast(publicError(cause), "error")
        }
    }

    const togglePause = async () => {
        try {
            if (state.status?.paused) {
                const notice = resumeNotice(await ports.resume(), "Fleet auto-ticks resumed.")
                ports.toast(notice.message, notice.variant)
            } else {
                await ports.pause()
                ports.toast("Fleet auto-ticks paused.", "warning")
            }
            await refresh()
        } catch (cause) {
            ports.toast(publicError(cause), "error")
        }
    }

    let restarting = false
    const restartLoop = async () => {
        if (restarting) return
        restarting = true
        try {
            const expectedSession = state.loop?.session
            await restartAndReport(
                ports.restartLoop,
                { ...(expectedSession ? { expectedSession } : {}), parent: ports.currentSession() },
                ports.toast,
            )
            await refresh()
        } finally {
            restarting = false
        }
    }

    const openTask = async (task: Pick<BoardTask, "id">): Promise<void> => {
        try {
            const full = (await ports.call("show", { id: task.id, reviews: true })) as BoardTask
            commit(openedTaskState(state, full))
        } catch (cause) {
            ports.toast(publicError(cause), "error")
        }
    }

    const openFromColumn = async (task: BoardTask): Promise<void> => {
        commit({ selectedId: task.id, lane: task.archived_at ? "archived" : (task.status as LaneId) })
        await openTask(task)
    }

    const closeDetail = () => {
        commit(detailBackState(state.trail))
    }

    const forgetDetail = () => {
        commit({ detail: null, trail: [] })
    }

    const focusLane = (id: LaneId) => {
        commit(focusLaneState(state.tasks, id, state.query, state.selectedId, activeSorts(), state.tagFilters))
    }

    const setLane = (id: LaneId) => {
        commit({ lane: id })
    }

    const moveLane = (delta: number) => {
        focusLane(moveLaneTarget(state.lane, delta))
    }

    const moveTask = (delta: number) => {
        const target = moveTaskTarget(
            state.tasks,
            state.lane,
            state.query,
            state.selectedId,
            delta,
            activeSorts(),
            state.tagFilters,
        )
        if (target) commit(target)
    }

    const selectTask = (id: string | null) => {
        commit({ selectedId: id })
    }

    const applyFilter = (value: string) => {
        commit({
            query: value,
            selectedId: filteredSelection(
                state.tasks,
                state.lane,
                value,
                state.selectedId,
                activeSorts(),
                state.tagFilters,
            ),
        })
    }

    const reselect = (tagFilters: TagFilters) => {
        commit({
            tagFilters,
            selectedId: filteredSelection(
                state.tasks,
                state.lane,
                state.query,
                state.selectedId,
                activeSorts(),
                tagFilters,
            ),
        })
    }

    const applyBoardTags = (tags: readonly string[]) => {
        reselect({ board: tags, lanes: state.tagFilters.lanes })
    }

    const applyLaneTags = (lane: LaneId, tags: readonly string[]) => {
        reselect(withLaneTags(state.tagFilters, lane, tags))
    }

    const boardTask = () =>
        boardTaskFor(state.tasks, state.lane, state.query, state.selectedId, activeSorts(), state.tagFilters)

    const currentTask = () =>
        currentTaskFor(state.tasks, state.query, state.selectedId, activeSorts(), state.tagFilters)

    const openLoop = () => {
        const sessionID = state.loop?.session
        if (!sessionID) return
        if (!ports.focusSession(sessionID)) {
            ports.navigateSession(sessionID)
        }
    }

    const orchestrator = () => orchestratorFor(state.loop, ports.currentSession())

    const openOrchestrator = () => {
        const parent = orchestrator()
        if (!parent) return
        if (!ports.focusSession(parent)) {
            ports.navigateSession(parent)
        }
    }

    return {
        state: () => state,
        subscribe: (listener) => {
            listeners.add(listener)
            return () => listeners.delete(listener)
        },
        refresh,
        ensureAndRefresh,
        tick,
        togglePause,
        restartLoop,
        openTask,
        openFromColumn,
        closeDetail,
        forgetDetail,
        focusLane,
        setLane,
        moveLane,
        moveTask,
        selectTask,
        applyFilter,
        applyBoardTags,
        applyLaneTags,
        boardTask,
        currentTask,
        openLoop,
        orchestrator,
        openOrchestrator,
        currentSession: ports.currentSession,
    }
}
