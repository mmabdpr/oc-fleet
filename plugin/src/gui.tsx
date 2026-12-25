import { For, Show, createEffect, createSignal, onCleanup, onMount } from "solid-js"
import { Schema } from "effect"
import { Command, MenuItem, Panel, Plugin, TitlebarItem, type Context } from "@opencode/plugin/gui"
import { DialogBody } from "./gui-dialog-body"
import { FleetGui, callServer, clearInbox } from "./gui-ipc"
import { redactSessionIds } from "./loop-session"
import { versionLabel } from "./version-label"
import { uiActionRecord, uiErrorRecord, uiViewRecord, withUiActionLogging, type UiLogRecord } from "./tui-types"
import {
    applyColumnSort,
    defaultSortState,
    deliveryStack,
    deliveryView,
    attachmentCount,
    attachmentSize,
    columnSort,
    detailMetaGroups,
    directionGlyph,
    flipColumnSort,
    sortChoiceOptions,
    sortDialogTitle,
    sortKeyLabel,
    sortLinkLabel,
    sortTasks,
    toggleSortSync,
} from "./ui-model"
import type { AttachmentMetadata, AttachmentTask, SortChoice, SortState } from "./ui-model"
import type { SelectOption } from "./ui-actions"
import { createAttachmentActions } from "./ui-actions"
import {
    BOARD_COLUMNS,
    boardTagButtonLabel,
    cardTagLine,
    columnTagButtonLabel,
    columnTasksFor,
    createBoardNavigation,
    nextSpinnerIndex,
    resetBoardSession,
    restoredSortState,
    spinnerFrame,
    storedSortState,
    withBoardTagInput,
    withColumnTagInput,
} from "./gui-board"
import { NO_TAG_FILTERS, type TagFilters } from "./tui-format"
import type { BoardSortStore } from "./gui-board"
import {
    createBrowserAddAttachment,
    createBrowserAttachmentPicker,
    createBrowserFileInput,
    guiAttachmentFailure,
    guiAttachmentPorts,
    guiAttachmentReveal,
} from "./gui-attachments"
import type { GlossaryView } from "./glossary-view.ts"
import type { GuiBridge, ShellContext } from "./gui-shell"
import {
    BOARD_TAB_ID,
    EMPTY_DETAIL_STATE,
    EMPTY_GLOSSARY_STATE,
    EMPTY_RULES_STATE,
    boardPresenceOf,
    clearStaleBoardTabs,
    compact,
    countsLine,
    createActionApi,
    createBoardActionsController,
    createDetailController,
    createRefreshController,
    staleLine,
    type StaleSnapshot,
    createGlossaryController,
    createRulesController,
    createSetupController,
    detailChildTasks,
    detailDependencyTasks,
    detailTrail,
    loadLine,
    message,
    parseMarkdown,
    hasText,
    visibleText,
    riskColor,
    statusTone,
    tickLine,
    verdictTone,
    when,
    type BoardTask,
    type DetailState,
    type GuiSession,
    type LoopInfo,
    type ProjectRule,
    type GlossaryState,
    type RulesState,
    type Status,
    type TaskDetail,
    type TaskLink,
    type BoardPresence,
} from "./gui-controller"

export type { GuiBridge, ShellContext } from "./gui-shell"

type LoggingGuiBridge = GuiBridge & {
    log(input: { root: string; records: readonly UiLogRecord[] }): Promise<unknown>
}
export {
    cancelOnWindowFocus,
    createBrowserAddAttachment,
    createBrowserAttachmentPicker,
    createBrowserFileInput,
    guiAttachmentFailure,
    guiAttachmentPorts,
    guiAttachmentReveal,
} from "./gui-attachments"
export type { PickerFallback } from "./gui-attachments"

const SortColumnSchema = Schema.Struct({
    key: Schema.Literals(["priority", "created", "updated", "completed", "started", "title", "size"]),
    direction: Schema.Literals(["asc", "desc"]),
})

const BoardSortSchema = Schema.Struct({
    sync: Schema.Boolean,
    active: Schema.optional(SortColumnSchema),
    columns: Schema.Record(Schema.String, SortColumnSchema),
})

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
            "command.restartLoop": "Fleet: Restart loop session",
            "command.add": "Fleet: Add task",
            "command.context": "Fleet: Workspace context",
            "board.refresh": "Refresh",
            "board.viewSide": "Side panel",
            "board.viewPopup": "Popup",
            "board.popupLayout": "This layout opens the Fleet board as a popup.",
            "board.run": "Run tick",
            "board.pause": "Pause ticks",
            "board.resume": "Resume ticks",
            "board.restartLoop": "Restart loop",
            "board.add": "Add task",
            "board.rules": "Rules",
            "board.glossary": "Glossary",
            "board.empty": "No tasks yet.",
            "board.noSession": "Open a session first.",
            "board.loop": "Fleet loop",
            "board.openLoop": "Open loop",
            "board.openOrchestrator": "Open orchestrator",
            "board.returnOrchestrator": "Return to orchestrator",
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
            log: async (input) => await callServer(ctx, input.root, "gui_log", { records: input.records }),
            tick: async (input) =>
                await callServer(ctx, input.root, "tick", {
                    force: input.force ?? true,
                    parent: input.parent,
                }),
            pause: async (input) => {
                const result = (await callServer(ctx, input.root, "pause", {})) as {
                    session?: string
                }
                const session = result.session
                if (session) {
                    await clearInbox(ctx, session).catch((error: unknown) => {
                        console.error(
                            `[oc-fleet] cannot clear paused loop inbox: ${redactSessionIds(message(error), session)}`,
                        )
                    })
                }
                return result
            },
            resume: async (input) => await callServer(ctx, input.root, "resume", {}),
            loop: async (input) => await callServer(ctx, input.root, "loop", {}),
            restartLoop: async (input) =>
                await callServer(ctx, input.root, "restart_loop", {
                    expected_session: input.expectedSession,
                    parent: input.parent,
                }),
        })
    },
    setup(ctx) {
        const session = () => ctx.sessions.current()
        const view = ctx.storage.store("board-view", {
            schema: Schema.Struct({ mode: Schema.Literals(["side", "popup"]) }),
            initial: { mode: "side" as const },
        })
        const sortStore = ctx.storage.store("board-sort", {
            schema: BoardSortSchema,
            initial: storedSortState(defaultSortState()),
        })
        const viewMode = () => view.value?.mode ?? "side"
        let boardDialog: { close: () => void } | undefined
        const panelKey = () => `${ctx.id}:board`
        const closePopup = () => {
            boardDialog?.close()
            boardDialog = undefined
        }
        const openPopup = (current: GuiSession) => {
            closePopup()
            const target = current as NonNullable<ReturnType<typeof session>>
            ctx.layout.close(panelKey(), target)
            boardDialog = ctx.dialogs.open((dialog) => (
                <BoardPopup
                    ctx={ctx}
                    session={target}
                    sortStore={sortStore}
                    onSwitchView={() => setup.switchView(target)}
                    onClose={() => {
                        boardDialog = undefined
                        dialog.close()
                    }}
                />
            ))
        }
        const openSide = (current: GuiSession) => {
            closePopup()
            const target = current as NonNullable<ReturnType<typeof session>>
            if (!ctx.layout.side.opened(target)) ctx.layout.side.toggle(target)
            ctx.layout.open(panelKey(), target)
        }
        const bridge = ctx.main(FleetGui) as LoggingGuiBridge
        const readPresence = async (directory: string): Promise<BoardPresence> => {
            const response = (await bridge.call({ root: directory, method: "ensure", params: {} })) as {
                result?: unknown
            }
            return boardPresenceOf(response.result)
        }
        // Setup ports carry mounted sessions, which hold the full host session ref
        // the layout reads and writes.
        type LayoutSession = Parameters<Context["layout"]["stored"]>[0]
        const layoutSession = (current: GuiSession) => current as unknown as LayoutSession
        const boardTabs = {
            boardPresence: readPresence,
            storedTabs: (ref: LayoutSession) => ctx.layout.stored(ref),
            closeTab: (ref: LayoutSession) => ctx.layout.close(panelKey(), ref),
        }
        const logSetupRecord = (record: UiLogRecord) => {
            const current = session()
            if (!current) return
            void bridge.log({ root: current.directory, records: [record] }).catch(() => undefined)
        }
        const setupController = createSetupController({
            session,
            t: (key) => ctx.t(key),
            toast: (description, variant) => {
                if (variant === "error") logSetupRecord(uiErrorRecord("action", "failed"))
                ctx.toast.show({ title: ctx.t("title"), description, variant })
            },
            dialogs: {
                alert: (options) => ctx.dialogs.alert(options),
                prompt: (options) => ctx.dialogs.prompt(options),
            },
            bridge: {
                call: (input) => bridge.call(input),
                tick: (input) => bridge.tick(input),
                pause: (input) => bridge.pause(input),
                resume: (input) => bridge.resume(input),
                loop: (input) => bridge.loop(input),
                restartLoop: (input) => bridge.restartLoop(input),
            },
            openTab: (server, id) => ctx.tabs.open({ server, id }, { focus: true }),
            boardPresence: readPresence,
            storedTabs: (current) => ctx.layout.stored(layoutSession(current)),
            closeTab: (current) => ctx.layout.close(panelKey(), layoutSession(current)),
            viewMode,
            setViewMode: (mode) =>
                view.update((draft) => {
                    draft.mode = mode
                }),
            openPopup,
            openSide,
            // Inbox and other layouts route a session without a shell tab. The
            // host keys the side region by tab and drops side-region writes for
            // those sessions, so the setup controller falls back to the popup.
            // Narrow viewports (under 768px) also never mount the side region,
            // and the board has no narrow-screen panel view, so treat them the
            // same way and open the layout-independent popup.
            // Upstream issue anomalyco/opencode#67681, fix PR #67716; the
            // fallback does not depend on that host fix landing.
            hasShellTab: (current) =>
                !ctx.layout.narrow() &&
                ctx.tabs
                    .list()
                    .some((tab) => tab.session?.id === current.id && tab.session.server.id === current.server.id),
        })
        const setup = withUiActionLogging(
            setupController,
            {
                open: "open",
                switchView: "switch_view",
                run: "run",
                openLoop: "open_loop",
                pause: "pause",
                resume: "resume",
                restartLoop: "restart_loop",
                add: "add",
                context: "context",
            },
            logSetupRecord,
        )

        // A stored board tab can outlive its board, or belong to a workspace that
        // never had one; it would keep the side region on the Fleet board where the
        // native review pane belongs. Clear it for open sessions, but only ask the
        // engine once a board tab is actually stored.
        createEffect(() => {
            for (const ref of ctx.sessions.list()) {
                if (!ref.location) continue
                if (!ctx.layout.stored(ref).includes(BOARD_TAB_ID)) continue
                void clearStaleBoardTabs([{ session: ref, directory: ref.location.directory }], boardTabs)
            }
        })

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
                    <Board
                        ctx={ctx}
                        session={props.session}
                        view="side"
                        sortStore={sortStore}
                        onSwitchView={() => setup.switchView(props.session)}
                    />
                ),
            }
        })

        ctx.add(Command, () => ({
            id: "open",
            title: ctx.t("command.open"),
            group: ctx.t("title"),
            slash: { name: "fleet" },
            run: setup.open,
        }))

        ctx.add(Command, () => ({
            id: "view",
            title: ctx.t("command.view"),
            group: ctx.t("title"),
            run: () => setup.switchView(),
        }))

        ctx.add(MenuItem, () => ({
            menu: "session.panel" as const,
            id: "board",
            title: ctx.t("panel.title"),
            icon: "folder" as const,
            description: "Kanban board",
            run: setup.open,
        }))

        ctx.add(TitlebarItem, () => ({
            id: "fleet",
            label: "Fleet",
            title: ctx.t("command.open"),
            icon: "folder" as const,
            run: setup.open,
        }))

        ctx.add(Command, () => ({
            id: "run",
            title: ctx.t("command.run"),
            group: ctx.t("title"),
            run: setup.run,
        }))

        ctx.add(Command, () => ({
            id: "loop",
            title: ctx.t("command.loop"),
            group: ctx.t("title"),
            run: setup.openLoop,
        }))

        ctx.add(Command, () => ({
            id: "pause",
            title: ctx.t("command.pause"),
            group: ctx.t("title"),
            run: setup.pause,
        }))

        ctx.add(Command, () => ({
            id: "resume",
            title: ctx.t("command.resume"),
            group: ctx.t("title"),
            run: setup.resume,
        }))

        ctx.add(Command, () => ({
            id: "restart-loop",
            title: ctx.t("command.restartLoop"),
            group: ctx.t("title"),
            run: setup.restartLoop,
        }))

        ctx.add(Command, () => ({
            id: "add",
            title: ctx.t("command.add"),
            group: ctx.t("title"),
            run: setup.add,
        }))

        ctx.add(Command, () => ({
            id: "context",
            title: ctx.t("command.context"),
            group: ctx.t("title"),
            run: setup.context,
        }))
    },
})

export function BoardPopup(props: {
    ctx: ShellContext
    session: GuiSession
    sortStore?: BoardSortStore
    onClose: () => void
    onSwitchView: () => void
}) {
    const ctx = props.ctx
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
            <DialogBody>
                <Board
                    ctx={props.ctx}
                    session={props.session}
                    view="popup"
                    sortStore={props.sortStore}
                    onSwitchView={props.onSwitchView}
                />
            </DialogBody>
        </ctx.ui.Dialog>
    )
}

export function Board(props: {
    ctx: ShellContext
    session: GuiSession
    view?: "side" | "popup"
    sortStore?: BoardSortStore
    onSwitchView?: () => void
}) {
    const ctx = props.ctx
    const bridge = ctx.main(FleetGui) as LoggingGuiBridge
    const call = (method: string, params: Record<string, unknown> = {}, root = props.session.directory) =>
        bridge.call({ root, method, params }) as Promise<{ result: unknown }>
    const logRecords = (root: string, records: readonly UiLogRecord[]) => {
        // Diagnostics are fire-and-forget; a failed log must never block the board.
        void bridge.log({ root, records }).catch(() => undefined)
    }
    const logStage = (root: string, event: string, data: Record<string, unknown> = {}) => {
        if (event === "gui_refresh_start" && data.trigger === "manual") {
            logRecords(root, [uiActionRecord("refresh")])
        } else if (event === "gui_refresh_end" && data.ok === false) {
            logRecords(root, [uiErrorRecord("refresh", "failed")])
        }
    }
    const logAction = (action: string, root = props.session.directory) => {
        logRecords(root, [uiActionRecord(action)])
    }
    const [status, setStatus] = createSignal<Status | null>(null)
    const [tasks, setTasks] = createSignal<BoardTask[]>([])
    const [loop, setLoop] = createSignal<LoopInfo | null>(null)
    const [filter, setFilter] = createSignal("")
    // View-local tag filters: never sent to the server and not persisted.
    const [tagFilters, setTagFilters] = createSignal<TagFilters>(NO_TAG_FILTERS)
    const [busy, setBusy] = createSignal(false)
    const [refreshing, setRefreshing] = createSignal(false)
    const [fleetMissing, setFleetMissing] = createSignal(false)
    const [loaded, setLoaded] = createSignal(false)
    const [loadingStage, setLoadingStage] = createSignal("")
    const [spinner, setSpinner] = createSignal("⠋")
    const [error, setError] = createSignal<string | null>(null)
    const [stale, setStale] = createSignal<StaleSnapshot | null>(null)
    const [staleNow, setStaleNow] = createSignal(Date.now())
    const [detailState, setDetailState] = createSignal<DetailState>(EMPTY_DETAIL_STATE)
    const [rulesState, setRulesState] = createSignal<RulesState>(EMPTY_RULES_STATE)
    const [glossaryState, setGlossaryState] = createSignal<GlossaryState>(EMPTY_GLOSSARY_STATE)
    const storedSort = (): SortState | undefined => {
        const store = props.sortStore
        if (!store?.ready()) return undefined
        const value = store.value
        return value ? restoredSortState(value) : undefined
    }
    const [sortState, setSortState] = createSignal<SortState>(storedSort() ?? defaultSortState())
    // The window store loads over IPC and is undefined on first mount; apply the
    // persisted state once it is ready. Local edits stay in the signal afterwards.
    let sortStoreApplied = storedSort() !== undefined
    createEffect(() => {
        if (sortStoreApplied) return
        const persisted = storedSort()
        if (!persisted) return
        sortStoreApplied = true
        setSortState(persisted)
    })
    const writeSortState = (next: SortState) => {
        setSortState(next)
        props.sortStore?.set(storedSortState(next))
    }
    const chooseSort = async (column: string) => {
        logAction("sort")
        const current = columnSort(sortState().columns, column)
        const choice = await ctx.dialogs.select<SortChoice>({
            title: sortDialogTitle(column),
            options: sortChoiceOptions(column).map((item) => ({ title: item.label, value: item.id })),
            current: current?.key ?? "default",
        })
        if (!choice) return
        writeSortState(applyColumnSort(sortState(), column, choice))
    }
    const toggleSortDirection = (column: string) => {
        logAction("sort_direction")
        writeSortState(flipColumnSort(sortState(), column))
    }
    const toggleSync = () => {
        logAction("toggle_sync")
        writeSortState(toggleSortSync(sortState()))
    }

    const refreshController = createRefreshController(
        {
            refreshing,
            loaded,
            fleetMissing,
            setRefreshing,
            setError,
            setStale: (value) => {
                setStaleNow(Date.now())
                setStale(value)
            },
            setFleetMissing,
            setLoadingStage,
            setTasks,
            setLoaded,
            setStatus,
            setLoop,
        },
        {
            defaultRoot: () => props.session.directory,
            call: (method, root, params) => call(method, params, root),
            loop: async (root) => (await bridge.loop({ root })) as LoopInfo,
            t: (key) => ctx.t(key),
            log: (root, event, data) => logStage(root, event, data),
            now: () => Date.now(),
            error: (text) => console.error(text),
        },
    )
    const refresh = async (root?: string, ensureEngine?: boolean, silent?: boolean) => {
        await refreshController.refresh({ root, ensureEngine, silent })
        // Keep an open glossary in step with the board so it is never stale.
        if (glossaryState().open) await glossaryController.refresh()
    }

    const detailController = createDetailController({
        show: async (id) => (await call("show", { id, reviews: true })).result as TaskDetail,
        onState: setDetailState,
    })
    const detail = () => detailState().task
    const detailId = () => detailState().id
    const detailHistory = () => detailState().history
    const detailLoading = () => detailState().loading
    const detailError = () => detailState().error
    const closeDetail = () => detailController.close()
    const openTask = async (id: string) => {
        logAction("open_task")
        return await detailController.open(id)
    }
    const openLinkedTask = async (id: string) => await detailController.openLinked(id)
    const backDetail = async () => await detailController.back()
    const jumpDetail = async (id: string, index: number) => await detailController.jump(id, index)

    const showToast = (description: string, variant?: "default" | "success" | "error") => {
        if (variant === "error") logRecords(props.session.directory, [uiErrorRecord("action", "failed")])
        ctx.toast.show({ title: ctx.t("title"), description, variant })
    }
    const glossaryController = createGlossaryController({
        call: (method, params) => call(method, params),
        onState: setGlossaryState,
    })
    const openGlossary = () => {
        logAction("glossary")
        glossaryController.open()
    }
    const closeGlossary = () => glossaryController.close()
    const rulesController = createRulesController({
        call: (method, params) => call(method, params),
        dialogs: {
            prompt: (options) => ctx.dialogs.prompt(options),
            select: <T,>(options: { title: string; options: readonly SelectOption<T>[]; current?: T }) =>
                ctx.dialogs.select(options),
            confirm: (options) => ctx.dialogs.confirm(options),
        },
        toast: showToast,
        onState: setRulesState,
    })
    const rules = () => rulesState().rules
    const rulesOpen = () => rulesState().open
    const rulesLoading = () => rulesState().loading
    const rulesError = () => rulesState().error
    const openRules = () => {
        logAction("rules")
        rulesController.open()
    }
    const closeRules = () => rulesController.close()
    const addRule = async () => await rulesController.add()
    const archiveRule = async (rule: ProjectRule) => await rulesController.archive(rule)
    const loadRules = async () => await rulesController.refresh()

    const actions = createBoardActionsController({
        root: () => props.session.directory,
        sessionId: () => props.session.id,
        paused: () => Boolean(status()?.paused),
        setBusy,
        setFilter,
        call: (method, params) => call(method, params),
        bridge: {
            tick: (input) => bridge.tick(input),
            pause: (input) => bridge.pause(input),
            resume: (input) => bridge.resume(input),
            restartLoop: (input) => bridge.restartLoop(input),
        },
        loopSession: () => loop()?.session,
        dialogs: {
            alert: (options) => ctx.dialogs.alert(options),
            confirm: (options) => ctx.dialogs.confirm(options),
            prompt: (options) => ctx.dialogs.prompt(options),
            select: <T,>(options: { title: string; options: readonly SelectOption<T>[]; current?: T }) =>
                ctx.dialogs.select(options),
        },
        toast: showToast,
        t: (key) => ctx.t(key),
        refresh: () => refresh(),
        detail: {
            task: () => detailState().task,
            id: () => detailState().id,
            open: async (id) => await detailController.open(id),
            refresh: async () => await detailController.refresh(),
        },
    })
    const attachmentApi = createActionApi(guiAttachmentPorts(ctx, props.session.directory, call))
    const attachmentActions = createAttachmentActions({
        api: attachmentApi,
        task: detail,
        refresh: detailController.refresh,
        reveal: guiAttachmentReveal(ctx, props.session.directory),
    })
    const addAttachment = createBrowserAddAttachment(
        createBrowserAttachmentPicker(createBrowserFileInput),
        attachmentActions.add,
        guiAttachmentFailure(ctx),
    )
    const run = async () => {
        logAction("run")
        await actions.run()
    }
    const togglePause = async () => {
        logAction(status()?.paused ? "resume" : "pause")
        await actions.togglePause()
    }
    const restartLoop = async () => {
        logAction("restart_loop")
        await actions.restartLoop()
    }
    const add = async () => {
        logAction("add")
        await actions.add()
    }
    const search = async () => {
        logAction("filter")
        await actions.search()
    }
    const task = async (preset?: string) => {
        logAction("task_actions")
        await actions.task(preset)
    }
    const fleetActions = async () => {
        logAction("fleet_actions")
        await actions.fleetActions()
    }
    const switchView = () => {
        logAction("switch_view")
        props.onSwitchView?.()
    }
    const openLoop = () => {
        logAction("open_loop")
        navigation.openLoop()
    }
    const openOrchestrator = () => {
        logAction("open_coordinator")
        navigation.openOrchestrator()
    }

    createEffect(() => {
        if (loaded() && !refreshing()) return
        let index = 0
        const timer = setInterval(() => {
            index = nextSpinnerIndex(index)
            setSpinner(spinnerFrame(index))
        }, 120)
        onCleanup(() => clearInterval(timer))
    })

    createEffect(() => {
        resetBoardSession(
            {
                clearStatus: () => setStatus(null),
                clearTasks: () => setTasks([]),
                clearLoop: () => setLoop(null),
                clearError: () => {
                    setError(null)
                    setStale(null)
                },
                clearFleetMissing: () => setFleetMissing(false),
                clearLoaded: () => setLoaded(false),
                closeDetail,
                closeRules,
                refresh: (root) => void refresh(root, true),
            },
            props.session.directory,
        )
    })

    const navigation = createBoardNavigation({
        sessionId: () => props.session.id,
        serverId: () => props.session.server.id,
        loop,
        openTab: (server, id) => ctx.tabs.open({ server, id }, { focus: true }),
        t: (key) => ctx.t(key),
    })

    onMount(() => {
        logRecords(props.session.directory, [uiViewRecord("board")])
        const timer = setInterval(() => {
            void refresh(props.session.directory, false, true)
        }, 3000)
        onCleanup(() => clearInterval(timer))
    })

    const visible = (columnStatus: string) =>
        sortTasks(
            columnTasksFor(tasks(), columnStatus, filter(), tagFilters()),
            columnSort(sortState().columns, columnStatus),
        )
    const promptTags = async (title: string, apply: (value: string) => TagFilters) => {
        const value = await ctx.dialogs.prompt({ title, placeholder: "tags, separated by spaces or commas" })
        if (value !== undefined) setTagFilters(apply(value))
    }
    const chooseBoardTags = async () => {
        logAction("tag_filter")
        await promptTags("Filter by tags", (value) => withBoardTagInput(tagFilters(), value))
    }
    const chooseColumnTags = async (column: string, title: string) => {
        logAction("column_tag_filter")
        await promptTags(`Filter ${title} by tags`, (value) => withColumnTagInput(tagFilters(), column, value))
    }

    const s = {
        root: {
            display: "flex",
            "flex-direction": "column",
            gap: "8px",
            padding: "10px",
            "font-size": "12px",
            height: "100%",
            "min-height": "0",
            "max-height": "100vh",
            overflow: "hidden",
            "box-sizing": "border-box",
            position: "relative",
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
            "min-height": "0",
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
            padding: "7px 2px",
            "font-size": "11px",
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
        cardTags: {
            "font-size": "10px",
            color: "var(--text-weak, #999)",
            overflow: "hidden",
            "white-space": "nowrap",
            "text-overflow": "ellipsis",
        },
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
                        <span style={s.muted}>{countsLine(status()!)}</span>
                        <span style={s.muted}>{versionLabel(status())}</span>
                    </Show>
                </div>

                <div style={s.row}>
                    <ctx.ui.Button size="small" onClick={() => void refresh(props.session.directory, true)}>
                        {ctx.t("board.refresh")}
                    </ctx.ui.Button>
                    <Show when={props.onSwitchView}>
                        <ctx.ui.Button size="small" variant="ghost" onClick={switchView}>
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
                        <ctx.ui.Button size="small" busy={busy()} onClick={() => void restartLoop()}>
                            {ctx.t("board.restartLoop")}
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
                        <ctx.ui.Button size="small" variant="ghost" onClick={openGlossary}>
                            {ctx.t("board.glossary")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => void search()}>
                            {ctx.t("board.search")}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={toggleSync}>
                            {sortLinkLabel(sortState().sync)}
                        </ctx.ui.Button>
                        <ctx.ui.Button size="small" variant="ghost" onClick={() => void chooseBoardTags()}>
                            {boardTagButtonLabel(tagFilters())}
                        </ctx.ui.Button>
                        <Show when={filter().length > 0}>
                            <ctx.ui.Button
                                size="small"
                                variant="ghost"
                                onClick={() => {
                                    logAction("clear_filter")
                                    setFilter("")
                                }}
                            >
                                Clear filter
                            </ctx.ui.Button>
                        </Show>
                        <Show when={loop()?.session}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={openLoop}>
                                {ctx.t("board.openLoop")}
                            </ctx.ui.Button>
                        </Show>
                        <Show when={navigation.orchestrator()}>
                            <ctx.ui.Button size="small" variant="ghost" onClick={openOrchestrator}>
                                {navigation.orchestratorButtonLabel()}
                            </ctx.ui.Button>
                        </Show>
                    </Show>
                </div>

                <Show when={!fleetMissing()}>
                    <Show when={status()}>
                        <div style={s.muted}>{loadLine(status()!)}</div>
                        <div style={s.muted}>{tickLine(status()!, loop())}</div>
                    </Show>

                    <Show when={refreshing() || !loaded()}>
                        <div style={s.loadingRow}>
                            <span>{spinner()}</span>
                            <span>{loadingStage() || ctx.t("board.loading")}</span>
                        </div>
                    </Show>

                    <Show when={stale()}>
                        <div style={s.errorRow} data-testid="board-stale">
                            <span style={s.muted}>{staleLine(stale()!, staleNow())}</span>
                            <ctx.ui.Button
                                size="small"
                                variant="ghost"
                                onClick={() => void refresh(props.session.directory, true)}
                            >
                                {ctx.t("board.retry")}
                            </ctx.ui.Button>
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
                    <For each={BOARD_COLUMNS}>
                        {(column) => {
                            const items = () => visible(column.id)
                            const sort = () => columnSort(sortState().columns, column.id)
                            return (
                                <div style={s.column}>
                                    <div style={s.columnHeader}>
                                        <span>{column.title}</span>
                                        <div style={{ display: "flex", gap: "0px", "align-items": "center" }}>
                                            <ctx.ui.Button
                                                size="small"
                                                variant="ghost"
                                                onClick={() => void chooseColumnTags(column.id, column.title)}
                                            >
                                                {columnTagButtonLabel(tagFilters(), column.id)}
                                            </ctx.ui.Button>
                                            <Show when={sort()}>
                                                {(current) => (
                                                    <ctx.ui.Button
                                                        size="small"
                                                        variant="ghost"
                                                        onClick={() => toggleSortDirection(column.id)}
                                                    >
                                                        {directionGlyph(current().direction)}
                                                    </ctx.ui.Button>
                                                )}
                                            </Show>
                                            <ctx.ui.Button
                                                size="small"
                                                variant="ghost"
                                                onClick={() => void chooseSort(column.id)}
                                            >
                                                {sort() ? sortKeyLabel(sort()!.key) : "Sort"}
                                            </ctx.ui.Button>
                                            <span style={s.muted}>{loaded() ? items().length : "…"}</span>
                                        </div>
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
                                                                {hasText(item.size) ? (
                                                                    <span style={s.badge}>
                                                                        {visibleText(item.size)}
                                                                    </span>
                                                                ) : null}
                                                                {hasText(item.risk) ? (
                                                                    <span
                                                                        style={{
                                                                            ...s.badge,
                                                                            color: riskColor(item.risk),
                                                                        }}
                                                                    >
                                                                        {visibleText(item.risk)}
                                                                    </span>
                                                                ) : null}
                                                                {Number.isFinite(item.priority) ? (
                                                                    <span style={s.badge}>P{item.priority}</span>
                                                                ) : null}
                                                            </div>
                                                            <div style={s.cardTitle}>{item.title}</div>
                                                            {cardTagLine(item) ? (
                                                                <div style={s.cardTags} data-testid="card-tags">
                                                                    {cardTagLine(item)}
                                                                </div>
                                                            ) : null}
                                                            <div style={s.cardMeta}>
                                                                {item.owner ? <span>{item.owner}</span> : null}
                                                                {item.deps.length > 0 ? (
                                                                    <span>deps {item.deps.length}</span>
                                                                ) : null}
                                                                {required > 0 ? (
                                                                    <span>{`review ${item.approvals}/${required}`}</span>
                                                                ) : null}
                                                                {item.quota_wait ? (
                                                                    <span style={s.warning}>waiting for quota</span>
                                                                ) : null}
                                                                {item.lease_expired ? (
                                                                    <span style={s.warning}>lease expired</span>
                                                                ) : null}
                                                                {item.integrated_at ? <span>integrated</span> : null}
                                                                {item.delivery?.pull_request_number ? (
                                                                    <span>{`PR #${item.delivery.pull_request_number} · CI ${item.delivery.checks_state ?? "?"} · review ${item.delivery.review_state ?? "?"}`}</span>
                                                                ) : null}
                                                                {deliveryStack(item.delivery) ? (
                                                                    <span>{deliveryStack(item.delivery)}</span>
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
                    ctx={ctx}
                    rules={rules()}
                    loading={rulesLoading()}
                    error={rulesError()}
                    onClose={closeRules}
                    onRefresh={() => void loadRules()}
                    onAdd={() => void addRule()}
                    onArchive={(rule) => void archiveRule(rule)}
                    onOpenTask={(id) => {
                        closeRules()
                        void openTask(id)
                    }}
                />
            </Show>

            <Show when={glossaryState().open}>
                <GlossaryPanel
                    ctx={ctx}
                    view={glossaryState().view}
                    loading={glossaryState().loading}
                    onClose={closeGlossary}
                    onRefresh={() => void glossaryController.refresh()}
                />
            </Show>

            <Show when={detailId()}>
                <TaskDetailPanel
                    ctx={ctx}
                    presentation={props.view === "popup" ? "modal" : "inline"}
                    id={detailId()!}
                    task={detail()}
                    loading={detailLoading()}
                    error={detailError()}
                    onClose={closeDetail}
                    onRefresh={() => void detailController.refresh()}
                    onBack={() => void backDetail()}
                    canBack={detailHistory().length > 0}
                    trail={detailTrail(detailHistory(), detailId(), tasks())}
                    onTrail={(id, index) => void jumpDetail(id, index)}
                    childTasks={detailChildTasks(detail(), tasks())}
                    dependencyTasks={detailDependencyTasks(detail(), tasks())}
                    onAddAttachment={addAttachment}
                    onOpenAttachment={attachmentActions.open}
                    onRemoveAttachment={attachmentActions.remove}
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

export function RulesPanel(props: {
    ctx: ShellContext
    rules: ProjectRule[]
    loading: boolean
    error: string | null
    onClose: () => void
    onRefresh: () => void
    onAdd: () => void
    onArchive: (rule: ProjectRule) => void
    onOpenTask: (id: string) => void
}) {
    const ctx = props.ctx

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

/** Read-only list of glossary terms, definitions, and the aliases to avoid. */
export function GlossaryPanel(props: {
    ctx: ShellContext
    view: GlossaryView
    loading: boolean
    onClose: () => void
    onRefresh: () => void
}) {
    const ctx = props.ctx
    const g = {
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
            padding: "12px",
        },
        panel: {
            display: "flex",
            "flex-direction": "column",
            width: "640px",
            "max-width": "100%",
            "max-height": "86vh",
            background: "var(--surface, #141414)",
            border: "1px solid var(--border-weak, #333)",
            "border-radius": "10px",
            overflow: "hidden",
            "min-height": "0",
        },
        header: {
            display: "flex",
            gap: "8px",
            "align-items": "center",
            "flex-wrap": "wrap",
            padding: "12px 16px",
            "border-bottom": "1px solid var(--border-weak, #2a2a2a)",
            "flex-shrink": "0",
        },
        heading: { "font-size": "16px", "font-weight": "600" },
        muted: { color: "var(--text-weak, #888)", "font-size": "12px" },
        spacer: { flex: "1 1 auto" },
        scroll: {
            display: "flex",
            "flex-direction": "column",
            gap: "10px",
            padding: "12px 16px 16px",
            "overflow-y": "auto" as const,
            flex: "1 1 auto",
            "min-height": "0",
        },
        card: {
            display: "flex",
            "flex-direction": "column",
            gap: "5px",
            padding: "10px 12px",
            background: "var(--surface-raised, #1a1a1a)",
            border: "1px solid var(--border-weak, #2e2e2e)",
            "border-radius": "6px",
            "min-width": "0",
        },
        term: { "font-size": "13px", "font-weight": "600", "overflow-wrap": "anywhere" as const },
        definition: { "font-size": "12px", "line-height": "1.5", "overflow-wrap": "anywhere" as const },
        chips: { display: "flex", gap: "5px", "flex-wrap": "wrap", "align-items": "center" },
        chip: {
            "font-family": "monospace",
            "font-size": "10px",
            padding: "1px 5px",
            "border-radius": "3px",
            border: "1px solid var(--border-weak, #333)",
            color: "var(--text-weak, #aaa)",
            "overflow-wrap": "anywhere" as const,
        },
        danger: { color: "var(--text-danger, #e06c75)", "font-size": "12px" },
    } as const

    return (
        <div style={g.backdrop} onClick={props.onClose}>
            <div style={g.panel} data-glossary-panel onClick={(event: MouseEvent) => event.stopPropagation()}>
                <div style={g.header}>
                    <span style={g.heading}>Project glossary</span>
                    <span style={g.muted}>{`${props.view.entries.length} terms`}</span>
                    <span style={g.spacer} />
                    <ctx.ui.Button size="small" onClick={props.onRefresh}>
                        Refresh
                    </ctx.ui.Button>
                    <ctx.ui.Button size="small" variant="ghost" onClick={props.onClose}>
                        Close
                    </ctx.ui.Button>
                </div>
                <div style={g.scroll}>
                    <Show when={props.view.state === "error"}>
                        <div style={g.danger}>{`Glossary unavailable: ${props.view.error}`}</div>
                    </Show>
                    <Show when={props.loading}>
                        <div style={g.muted}>Loading glossary…</div>
                    </Show>
                    <Show when={!props.loading && props.view.state === "empty"}>
                        <div style={g.muted}>No glossary terms recorded.</div>
                    </Show>
                    <For each={props.view.entries}>
                        {(entry) => (
                            <div style={g.card}>
                                <div style={g.term}>{entry.term}</div>
                                <div style={g.definition}>{entry.definition}</div>
                                <Show when={entry.aliases.length > 0}>
                                    <div style={g.chips}>
                                        <span style={g.muted}>avoid:</span>
                                        <For each={entry.aliases}>{(alias) => <span style={g.chip}>{alias}</span>}</For>
                                    </div>
                                </Show>
                            </div>
                        )}
                    </For>
                </div>
            </div>
        </div>
    )
}

export function TaskDetailPanel(props: {
    ctx: ShellContext
    // "modal" is the centered card over a dimmed backdrop (popup layout);
    // "inline" fills the hosting panel so the side panel never opens a popup.
    presentation?: "modal" | "inline"
    id: string
    task: (TaskDetail & AttachmentTask) | null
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
    onAddAttachment?: () => Promise<void>
    onOpenAttachment?: (attachment: AttachmentMetadata) => Promise<void>
    onRemoveAttachment?: (attachment: AttachmentMetadata) => Promise<void>
    onActions: () => void
    onOpenTask: (id: string) => void
}) {
    const ctx = props.ctx
    const task = () => props.task
    const attachments = () => task()?.attachments ?? []
    const metaGroups = () => {
        const value = task()
        if (!value) return []
        return detailMetaGroups(value, props.id)
    }
    const delivery = () => deliveryView(task()?.delivery)

    const inline = () => props.presentation === "inline"
    const d = {
        inlineBackdrop: {
            position: "absolute",
            top: "0",
            right: "0",
            bottom: "0",
            left: "0",
            "z-index": 5,
            display: "flex",
            "min-height": "0",
            overflow: "hidden",
            background: "var(--surface, #141414)",
        },
        inlinePanel: {
            display: "flex",
            "flex-direction": "column",
            width: "100%",
            "min-width": "0",
            "min-height": "0",
            overflow: "hidden",
            background: "var(--surface, #141414)",
        },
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
            "box-sizing": "border-box",
            overflow: "hidden",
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
        // The single vertical scroller. A grid (not a flex column) keeps every
        // section at its content height: flex items would shrink to fit the
        // viewport, so nothing would ever overflow and there would be nothing to scroll.
        scroll: {
            flex: "1 1 auto",
            "overflow-y": "auto",
            "overflow-x": "hidden",
            padding: "16px 20px 24px",
            display: "grid",
            "grid-template-columns": "minmax(0, 1fr)",
            "grid-auto-rows": "max-content",
            "align-content": "start",
            gap: "18px",
            "min-height": "0",
            "overscroll-behavior": "contain",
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
        <div style={inline() ? d.inlineBackdrop : d.backdrop} onClick={inline() ? undefined : props.onClose}>
            <div style={inline() ? d.inlinePanel : d.panel} onClick={(event: MouseEvent) => event.stopPropagation()}>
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

                        <For each={metaGroups()}>
                            {(group) => (
                                <div style={d.section}>
                                    <span style={d.sectionTitle}>{group.title}</span>
                                    <div style={d.grid}>
                                        <For each={group.rows}>
                                            {(row) => (
                                                <div style={d.metaRow}>
                                                    <span style={d.label}>{row.label}</span>
                                                    <div
                                                        style={
                                                            row.linkId
                                                                ? d.link
                                                                : row.id === "risk"
                                                                  ? { ...d.value, color: riskColor(row.value) }
                                                                  : d.value
                                                        }
                                                        onClick={
                                                            row.linkId ? () => props.onOpenTask(row.linkId) : undefined
                                                        }
                                                    >
                                                        {row.value}
                                                    </div>
                                                </div>
                                            )}
                                        </For>
                                    </div>
                                </div>
                            )}
                        </For>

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
                            <span style={d.sectionTitle}>{`Attachments (${attachmentCount(task()!)})`}</span>
                            <Show when={attachments().length > 0} fallback={<div style={d.empty}>No attachments.</div>}>
                                <For each={attachments()}>
                                    {(attachment) => (
                                        <div style={d.review}>
                                            <div style={d.reviewHead}>
                                                <span style={d.value}>{attachment.display_name}</span>
                                                <span style={d.muted}>{attachment.media_type}</span>
                                                <span style={d.muted}>{attachmentSize(attachment.byte_size)}</span>
                                            </div>
                                            <div style={d.muted}>{attachment.storage_path}</div>
                                            <div style={d.row}>
                                                <ctx.ui.Button
                                                    size="small"
                                                    variant="ghost"
                                                    onClick={() => void props.onOpenAttachment?.(attachment)}
                                                >
                                                    Open
                                                </ctx.ui.Button>
                                                <ctx.ui.Button
                                                    size="small"
                                                    variant="ghost"
                                                    onClick={() => void props.onRemoveAttachment?.(attachment)}
                                                >
                                                    Remove
                                                </ctx.ui.Button>
                                            </div>
                                        </div>
                                    )}
                                </For>
                            </Show>
                            <div style={d.row}>
                                <ctx.ui.Button size="small" onClick={() => void props.onAddAttachment?.()}>
                                    Add attachment
                                </ctx.ui.Button>
                            </div>
                        </div>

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
                                <div style={d.value}>{delivery()?.summary}</div>
                                <div style={d.muted}>{delivery()?.bar}</div>
                                <div
                                    style={d.muted}
                                >{`${delivery()?.checks} · review ${delivery()?.review} · ${delivery()?.merge}`}</div>
                                <Show when={delivery()?.stack}>
                                    <div style={d.muted}>{delivery()?.stack}</div>
                                </Show>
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
