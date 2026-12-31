/** @jsxImportSource @opentui/solid */
import { For, Show, createEffect, createMemo, createSignal, onCleanup, onMount } from "solid-js"
import { spawn } from "node:child_process"
import { readFile, stat } from "node:fs/promises"
import { basename } from "node:path"
import { TextAttributes, type ScrollBoxRenderable } from "@opentui/core"
import { Plugin, usePlugin } from "@opencode/plugin/tui"
import { FleetRpc } from "./rpc"
import { engineFor } from "./engine"
import { nodeEnginePorts } from "./ports"
import { versionLabel } from "./version-label"
import {
    uiActionRecord,
    uiErrorRecord,
    uiViewRecord,
    withUiActionLogging,
    type BoardTask,
    type LoopInfo,
    type UiLogRecord,
} from "./tui-types"
import {
    LANES,
    SELECTION_GUTTER,
    deliveryBar,
    laneCounts,
    parseMarkdown,
    resolveTuiTheme,
    riskToneColor,
    statusGlyph,
    statusRole,
    truncate,
    type LaneId,
    taskTags,
    type TagFilters,
} from "./tui-format"
import {
    chooseFleetCommand,
    chooseTaskAction,
    createLocalAttachmentPicker,
    createTuiAttachmentHandler,
    refreshDetailTask,
    runTaskAction,
    storedAttachmentRevealer,
    storedFileOpener,
} from "./ui-actions"
import {
    applyColumnSort,
    attachmentCount,
    columnSort,
    defaultSortState,
    deliveryStack,
    deliveryView,
    detailMetaGroups,
    detailSectionIds,
    directionHint,
    flipColumnSort,
    loopView,
    quotaView,
    sortChoiceOptions,
    sortDialogTitle,
    sortKeyLabel,
    sortLinkLabel,
    topologicalRank,
    topologicalSortActive,
    topologicalSortWarning,
    statsView,
    syncView,
    toggleSortSync,
    TASK_DETAIL_SECTIONS,
} from "./ui-model"
import type { AttachmentMetadata, AttachmentTask, ColumnSorts, SortChoice, SortState } from "./ui-model"
import {
    BOARD_LANES,
    PANEL,
    createActionApi,
    createBoardController,
    createDialogTracker,
    createFleetActions,
    laneTasksFor,
    referenceFor,
    selectedTaskFor,
    type EnsureResult,
    type PauseResult,
    type TickResult,
    type ViewMode,
} from "./tui-controller"
import { boardCommands, detailCommands, globalCommands } from "./tui-keys"
import { createPanelActions, scrollDetail } from "./tui-panel"
import {
    attachmentLine,
    blockedRow,
    CARD_TEXT_WIDTH,
    capacityLine,
    cardTitleIndent,
    cardTitleLines,
    childLine,
    columnScrollLeft,
    cycleIndex,
    detailHeaderLines,
    detailStatusLine,
    displayWidth,
    distributionLine,
    eventLine,
    fieldRow,
    fitLine,
    LANE_WIDTH,
    laneRow,
    loopLine,
    markdownBlockView,
    metadataRow,
    needsTickLine,
    needsTickTone,
    pausedHeader,
    popupBoardLine,
    popupBoardBasis,
    popupSize,
    reviewLine,
    scrollViewportHeight,
    sectionHeading,
    selectedCardScrollTop,
    sortLaneFor,
    tagChipLine,
    tagFilterLabel,
    taskCardMeta,
    taskFlagLine,
    throughputLine,
    verificationLine,
    wipLine,
} from "./tui-view"

const [dialogOpen, setDialogOpen] = createSignal(false)
const dialogTracker = createDialogTracker((open) => setDialogOpen(open))

type DetachedProcess = {
    on(event: "error", listener: (error: Error) => void): void
    unref(): void
}
type SpawnProcess = (
    command: string,
    args: string[],
    options: { detached: boolean; stdio: "ignore" },
) => DetachedProcess

/** Spawn a detached process for opening a stored attachment; injectable for tests. */
export function detachedRunner(spawnProcess: SpawnProcess): (command: string, args: string[]) => void {
    return (command, args) => {
        const child = spawnProcess(command, args, { detached: true, stdio: "ignore" })
        // A missing system opener must not surface as an uncaught child error.
        child.on("error", () => {})
        child.unref()
    }
}

/**
 * Footer hints shown above the close action, in display order. The popup has a
 * fixed height and fits two wrapped hint rows (the close action shares the
 * second), so it drops the mouse hint to make room for the tag hint; the panel
 * keeps every hint.
 */
const FOOTER_HINTS_HEAD = [
    "↑↓ task · ←→ lane · enter open · a actions",
    "r refresh/check again · / filter · v view · esc close",
    "/fleet maintenance · /fleet sync",
]
const TAG_HINT = "g/f tags · /fleet restart-loop"
const TICK_HINT = "t tick · p pause/resume · s sort · d direction · y link sorts"

export function footerHintLines(viewMode: ViewMode): string[] {
    const mouse = viewMode === "popup" ? "" : " · click/wheel work"
    return [...FOOTER_HINTS_HEAD, TAG_HINT, TICK_HINT, `l loop · c orchestrator${mouse}`]
}

/** The board's per-attachment size limit, mirrored so the client can precheck. */
export const MAX_ATTACHMENT_BYTES = 10 * 1024 * 1024

export type LocalFilePorts = {
    size(path: string): Promise<number>
    read(path: string): Promise<Uint8Array>
}

/** Reject an oversize local file before reading it, matching the board message. */
export function localAttachmentReader(
    ports: LocalFilePorts,
    limit: number = MAX_ATTACHMENT_BYTES,
): (path: string) => Promise<Uint8Array> {
    return async (path) => {
        const size = await ports.size(path)
        if (size > limit) {
            throw new Error(`attachment is ${size} bytes; the limit is ${limit} bytes`)
        }
        return await ports.read(path)
    }
}

const localFilePorts: LocalFilePorts = {
    size: async (path) => (await stat(path)).size,
    read: async (path) => new Uint8Array(await readFile(path)),
}

/** Read a local attachment path at the filesystem boundary. */
export async function readLocalAttachment(path: string): Promise<Uint8Array> {
    return await localAttachmentReader(localFilePorts)(path)
}

export default Plugin.define({
    id: "oc-fleet.tui",
    async setup(ctx) {
        const location = () => ctx.location ?? ctx.data.location.default()
        const root = () => location().directory
        const rpc = () => ctx.client.rpc(FleetRpc)
        const logRecord = (record: UiLogRecord) => {
            void (async () => {
                try {
                    await rpc().tui_log({ root: root(), records: [record] }, { location: location() })
                } catch {
                    // Diagnostics are fire-and-forget and must never affect UI control flow.
                }
            })()
        }
        const [view, setView] = ctx.storage.store<{ mode: ViewMode }>("oc-fleet-tui-view", {
            initial: { mode: "panel" },
        })
        const popupBackground = () => resolveTuiTheme(ctx.theme).background

        const call = async (method: string, params: Record<string, unknown> = {}) => {
            const response = (await rpc().call({ root: root(), method, params }, { location: location() })) as {
                result: unknown
            }
            return response.result
        }

        const toast = (text: string, variant: "info" | "success" | "warning" | "error" = "success") => {
            if (variant === "error") logRecord(uiErrorRecord("action", "failed"))
            ctx.ui.toast.show({ message: text, variant })
        }
        const routeSession = () => {
            const route = ctx.ui.router.current()
            return route.type === "session" ? String(route.sessionID) : undefined
        }

        const fleetActions = createFleetActions({
            root,
            viewMode: () => view.mode,
            setViewMode: (mode) => {
                void setView((draft) => {
                    draft.mode = mode
                })
            },
            routeIsSession: () => ctx.ui.router.current().type === "session",
            openPanel: (mode) => ctx.ui.panel.open(PANEL, { presentation: mode === "popup" ? "fullscreen" : "panel" }),
            closePanel: () => {
                ctx.ui.panel.close()
            },
            dialog: dialogTracker.wrap(ctx.ui.dialog),
            toast,
            logError: (text) => {
                logRecord(uiErrorRecord("action", "failed"))
                console.error(text)
            },
            currentSession: routeSession,
            focusSession: (sessionID) => ctx.ui.tabs.focus(sessionID),
            navigateSession: (sessionID) => ctx.ui.router.navigate({ type: "session", sessionID }),
            call,
            initDirect: async () => {
                await engineFor(root(), { ports: nodeEnginePorts }).call("init", {}, root())
            },
            ensure: async () => (await rpc().ensure({ root: root() }, { location: location() })) as EnsureResult,
            loop: async () => (await rpc().loop({ root: root() }, { location: location() })) as LoopInfo,
            tick: async (input) =>
                (await rpc().tick({ root: root(), ...input }, { location: location() })) as TickResult,
            pause: async () => (await rpc().pause({ root: root() }, { location: location() })) as PauseResult,
            resume: async () => rpc().resume({ root: root() }, { location: location() }),
            restartLoop: async (input) =>
                await rpc().restart_loop(
                    {
                        root: root(),
                        ...(input.expectedSession ? { expected_session: input.expectedSession } : {}),
                        ...(input.parent ? { parent: input.parent } : {}),
                    },
                    { location: location() },
                ),
            inboxList: async (sessionID) =>
                (await ctx.client.session.inbox.list({ sessionID })).map((item) =>
                    item.type === "user" ? { id: item.id, text: item.payload.text } : { id: item.id },
                ),
            inboxCancel: (sessionID, inboxID) => ctx.client.session.inbox.cancel({ sessionID, inboxID }),
        })
        const actions = withUiActionLogging(
            fleetActions,
            {
                open: "open",
                closeBoard: "close_board",
                toggleView: "toggle_view",
                selectViewMode: "select_view",
                openLoop: "open_loop",
                init: "init",
                run: "run",
                pause: "pause",
                resume: "resume",
                restartLoop: "restart_loop",
                rules: "rules",
                maintenance: "maintenance",
                sync: "sync",
                remember: "remember",
                add: "add",
                task: "task_actions",
                help: "help",
                showContext: "context",
                handleArgument: "handle_argument",
            },
            logRecord,
        )

        ctx.ui.slot({
            append: "session.panel",
            render: (panel) => (
                <Show when={panel.name === PANEL}>
                    <Show
                        when={view.mode === "popup"}
                        fallback={
                            <BoardPanel
                                viewMode="panel"
                                outerWidth={panel.width}
                                panelFocused={panel.focused}
                                onClose={panel.close}
                                onToggleView={actions.toggleView}
                                onHelp={() => void actions.help()}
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
                                outerWidth={popupSize(Number(ctx.renderer.width), Number(ctx.renderer.height)).width}
                                panelFocused={panel.focused}
                                onClose={panel.close}
                                onToggleView={actions.toggleView}
                                onHelp={() => void actions.help()}
                            />
                        </box>
                    </Show>
                </Show>
            ),
        })

        ctx.keymap.layer(() => ({
            mode: "global",
            priority: 20,
            commands: globalCommands(actions, () => !dialogOpen()),
        }))
    },
})

function BoardPanel(props: {
    viewMode: ViewMode
    outerWidth: number
    panelFocused: boolean
    onClose: () => void
    onToggleView: () => void
    onHelp?: () => void
}) {
    const ctx = usePlugin()
    const location = () => ctx.location ?? ctx.data.location.default()
    const root = () => location().directory
    const rpc = () => ctx.client.rpc(FleetRpc)
    const logRecord = (record: UiLogRecord) => {
        try {
            void Promise.resolve(rpc().tui_log({ root: root(), records: [record] }, { location: location() })).catch(
                () => undefined,
            )
        } catch {
            // Diagnostics are fire-and-forget and must never affect UI control flow.
        }
    }
    const [detailScroller, setDetailScroller] = createSignal<ScrollBoxRenderable | undefined>(undefined)
    const [selectedAttachmentId, setSelectedAttachmentId] = createSignal<string | undefined>(undefined)

    const call = async (method: string, params: Record<string, unknown> = {}) => {
        const response = (await rpc().call({ root: root(), method, params }, { location: location() })) as {
            result: unknown
        }
        return response.result
    }

    const toast = (text: string, variant: "info" | "success" | "warning" | "error" = "success") => {
        if (variant === "error") logRecord(uiErrorRecord("action", "failed"))
        ctx.ui.toast.show({ message: text, variant })
    }
    const dialog = dialogTracker.wrap(ctx.ui.dialog)
    const api = () => createActionApi({ root, call, dialog, toast })

    const [sortStore, setSortStore] = ctx.storage.store<SortState>("oc-fleet-tui-sort", {
        initial: defaultSortState(),
    })
    const storedSort = sortStore as Partial<SortState>
    const [sortState, setSortState] = createSignal<SortState>(
        storedSort.columns
            ? { sync: Boolean(storedSort.sync), active: storedSort.active, columns: { ...storedSort.columns } }
            : defaultSortState(),
    )

    const rawController = createBoardController({
        call,
        ensure: async () => (await rpc().ensure({ root: root() }, { location: location() })) as EnsureResult,
        loop: async () => (await rpc().loop({ root: root() }, { location: location() })) as LoopInfo,
        tick: async (input) => (await rpc().tick({ root: root(), ...input }, { location: location() })) as TickResult,
        pause: async () => (await rpc().pause({ root: root() }, { location: location() })) as PauseResult,
        resume: async () => rpc().resume({ root: root() }, { location: location() }),
        restartLoop: async (input) =>
            await rpc().restart_loop(
                {
                    root: root(),
                    ...(input.expectedSession ? { expected_session: input.expectedSession } : {}),
                    ...(input.parent ? { parent: input.parent } : {}),
                },
                { location: location() },
            ),
        toast,
        focusSession: (sessionID) => ctx.ui.tabs.focus(sessionID),
        navigateSession: (sessionID) => ctx.ui.router.navigate({ type: "session", sessionID }),
        currentSession: () => {
            const route = ctx.ui.router.current()
            return route.type === "session" ? String(route.sessionID) : undefined
        },
        sorts: () => sortState().columns,
    })
    const controller = withUiActionLogging(
        rawController,
        {
            ensureAndRefresh: "refresh",
            tick: "tick",
            togglePause: "pause",
            restartLoop: "restart_loop",
            openTask: "open_task",
            openFromColumn: "open_task",
            closeDetail: "close",
            forgetDetail: "close_detail",
            focusLane: "select_lane",
            setLane: "select_lane",
            moveLane: "move_lane",
            moveTask: "move_task",
            selectTask: "select_task",
            applyFilter: "filter",
            openLoop: "open_loop",
            openOrchestrator: "open_coordinator",
        },
        logRecord,
    )
    const [board, setBoard] = createSignal(controller.state())
    const unsubscribe = controller.subscribe((next) => setBoard(next))
    onCleanup(unsubscribe)

    const persistSortState = (next: SortState) => {
        setSortState(next)
        void setSortStore((draft) => {
            draft.sync = next.sync
            draft.active = next.active
            draft.columns = next.columns
        })
    }
    const chooseSort = async (column: LaneId | undefined) => {
        if (!column) return
        logRecord(uiActionRecord("sort"))
        const current = columnSort(sortState().columns, column)
        const choice = await dialog.select<SortChoice>({
            title: sortDialogTitle(column),
            options: sortChoiceOptions(column).map((item) => ({ title: item.label, value: item.id })),
            current: current?.key ?? "default",
        })
        if (!choice) return
        persistSortState(applyColumnSort(sortState(), column, choice))
    }
    const toggleSortDirection = (column: LaneId | undefined) => {
        if (!column) return
        persistSortState(flipColumnSort(sortState(), column))
    }
    const toggleSync = () => {
        persistSortState(toggleSortSync(sortState()))
    }

    const attachmentApi = api()
    const pickAttachment = createLocalAttachmentPicker({
        prompt: attachmentApi.prompt,
        read: readLocalAttachment,
        fileName: basename,
    })
    const attachmentHandler = createTuiAttachmentHandler({
        api,
        state: board,
        pick: pickAttachment,
        reveal: storedAttachmentRevealer(root, storedFileOpener(process.platform, detachedRunner(spawn))),
        refresh: refreshDetailTask(board, controller.refresh, controller.openTask),
    })

    onMount(() => {
        logRecord(uiViewRecord("board"))
        // Start the board immediately. `call` starts the engine if needed; the
        // explicit ensure/version check is reserved for the manual Refresh action.
        void controller.refresh()
        const timer = setInterval(() => {
            if (!board().fleetMissing) void controller.refresh(false, true)
        }, 3000)
        onCleanup(() => clearInterval(timer))
    })

    const panel = createPanelActions({
        api,
        board,
        boardTask: controller.boardTask,
        prompt: (value) =>
            dialog.prompt({
                title: "Filter tasks",
                placeholder: "id, title, owner, touch, or sync reference",
                value,
            }),
        promptTags: (title, value) =>
            dialog.prompt({
                title,
                placeholder: "space or comma separated tags; empty clears",
                value,
            }),
        tagLane: () => sortLaneFor(controller.state().lane, controller.boardTask()),
        openTask: controller.openTask,
        refresh: controller.refresh,
        forgetDetail: controller.forgetDetail,
        applyFilter: controller.applyFilter,
        applyBoardTags: controller.applyBoardTags,
        applyLaneTags: controller.applyLaneTags,
        chooseAction: chooseTaskAction,
        runAction: runTaskAction,
    })

    const detailAttachments = () => board().detail?.attachments ?? []
    const selectedAttachmentIndex = () => {
        const items = detailAttachments()
        if (items.length === 0) return -1
        const index = items.findIndex((item) => item.id === selectedAttachmentId())
        return index >= 0 ? index : 0
    }
    const selectedAttachment = () => {
        const index = selectedAttachmentIndex()
        return index >= 0 ? detailAttachments()[index] : undefined
    }
    const cycleAttachment = (delta: number) => {
        const items = detailAttachments()
        if (items.length === 0) return
        const next = items[cycleIndex(selectedAttachmentIndex(), delta, items.length)]
        setSelectedAttachmentId(next.id)
    }
    const attachmentAction = (action: "open" | "remove") => {
        logRecord(uiActionRecord(action === "open" ? "attachment_open" : "attachment_remove"))
        const attachment = selectedAttachment()
        if (attachment) void attachmentHandler(action, attachment)
    }
    const openLoop = () => controller.openLoop()
    const currentSession = () => controller.currentSession()
    // Track the board signal so the affordance appears once the async loop load lands.
    const orchestrator = () => (board().loop ? controller.orchestrator() : undefined)
    const openOrchestrator = () => controller.openOrchestrator()
    const sortLane = () => sortLaneFor(controller.state().lane, controller.boardTask())

    ctx.keymap.layer(() => ({
        mode: "global",
        priority: 60,
        enabled: () => props.panelFocused && !dialogOpen() && board().detail !== null,
        commands: detailCommands({
            back: controller.closeDetail,
            actions: () => {
                void panel.actOn(board().detail!)
            },
            scroll: (delta) => scrollDetail(detailScroller()!, delta),
            previousAttachment: () => cycleAttachment(-1),
            nextAttachment: () => cycleAttachment(1),
            addAttachment: () => void attachmentHandler("add"),
            openAttachment: () => attachmentAction("open"),
            removeAttachment: () => attachmentAction("remove"),
        }),
    }))

    ctx.keymap.layer(() => ({
        mode: "global",
        priority: 50,
        enabled: () => props.panelFocused && !dialogOpen() && board().detail === null,
        commands: boardCommands({
            moveTask: controller.moveTask,
            moveLane: controller.moveLane,
            open: () => void panel.openBoardTask(),
            actions: () => void panel.actionsBoardTask(),
            refresh: () => void controller.ensureAndRefresh(),
            tick: () => void controller.tick(),
            togglePause: () => void controller.togglePause(),
            sort: () => void chooseSort(sortLane()),
            direction: () => toggleSortDirection(sortLane()),
            sync: toggleSync,
            loop: () => void openLoop(),
            orchestrator: () => void openOrchestrator(),
            filter: () => void panel.filter(),
            boardTags: () => void panel.boardTags(),
            laneTags: () => void panel.laneTags(),
            close: props.onClose,
            toggleView: props.onToggleView,
            help: () => props.onHelp?.(),
        }),
    }))

    const counts = () => board().status!.counts
    const laneCount = () => laneCounts(board().tasks)
    const selectedTask = () =>
        selectedTaskFor(board().tasks, board().query, board().selectedId, sortState().columns, board().tagFilters)
    const currentTask = () => selectedTask()
    const wip = () => board().status?.wip
    const deliveryPending = () => board().status?.delivery_pending
    const blockedReasons = () => board().stats?.blocked_reasons ?? {}
    const metrics = () => statsView(board().stats)
    const loopDetails = () => loopView(board().loop, board().loopState)
    const syncDetails = () => syncView(board().sync ?? undefined)
    const tokens = resolveTuiTheme(ctx.theme)
    const text = tokens.text
    const weak = tokens.weak
    const muted = tokens.muted
    const accent = tokens.accent
    const errorColor = tokens.danger
    const warningColor = tokens.running
    const successColor = tokens.success
    const maxLane = () => Math.max(1, ...LANES.map((item) => laneCount()[item.id]))
    const maxBlocked = () => Math.max(1, ...Object.values(blockedReasons()))

    const popup = () => popupSize(Number(ctx.renderer.width), Number(ctx.renderer.height))
    // Very short terminals keep the board visible by collapsing the panel
    // diagnostics to the work-in-progress and tick lines.
    const compactPanel = () => Number(ctx.renderer.height) < 30
    // Panel content sits inside one cell of horizontal padding; the popup adds
    // a border on each side as well. Every summary line is fitted to this width
    // so a long value cannot overprint the next row or cell.
    const contentWidth = () => Math.max(1, props.outerWidth - (props.viewMode === "popup" ? 4 : 2))
    const line = (value: string, width = contentWidth()) => fitLine(value, width)
    // The error text shares a row with the retry affordance, so it gets the
    // columns the action and the flex gap leave behind. The row also wraps as
    // a backstop for panes narrower than the action itself.
    const retryLabel = "[ retry ]"
    const errorWidth = () => Math.max(1, contentWidth() - displayWidth(retryLabel) - 1)
    const sortWarning = () => topologicalSortWarning(board().tasks, sortState().columns)
    const tickColor = () => {
        const tone = needsTickTone(board().status)
        return tone === "success" ? successColor : tone === "warning" ? warningColor : muted
    }

    return (
        <box
            flexDirection="column"
            flexGrow={props.viewMode === "panel" ? 1 : 0}
            width={props.viewMode === "popup" ? popup().width : undefined}
            height={props.viewMode === "popup" ? popup().height : undefined}
            border={props.viewMode === "popup"}
            borderColor={props.viewMode === "popup" ? tokens.line : undefined}
            backgroundColor={props.viewMode === "popup" ? tokens.panel : undefined}
            padding={1}
            gap={1}
        >
            <box flexDirection="row" gap={2} flexWrap="wrap" flexShrink={0}>
                <text fg={text} attributes={TextAttributes.BOLD} onMouseDown={props.onToggleView}>
                    Fleet board
                </text>
                <text fg={accent} onMouseDown={props.onToggleView}>{`[ view: ${props.viewMode} ]`}</text>
                <text fg={muted} onMouseDown={props.onClose}>
                    [ close ]
                </text>
                <Show when={board().detail}>
                    <text fg={accent} onMouseDown={controller.closeDetail}>
                        [ ← back ]
                    </text>
                    {/* Host dialogs dismiss on the release that follows a press, so
                        dialog-opening controls trigger on mouse release. */}
                    <text
                        fg={muted}
                        onMouseUp={() => {
                            void panel.actOn(board().detail!)
                        }}
                    >
                        [ actions ]
                    </text>
                </Show>
                <text fg={muted}>{line(`${pausedHeader(board().status)}${board().status?.root ?? root()}`)}</text>
            </box>

            <Show when={board().status && props.viewMode === "panel"}>
                <text fg={muted}>{line(versionLabel(board().status))}</text>
            </Show>

            <Show when={board().fleetMissing}>
                <box flexDirection="column" gap={1} paddingTop={1}>
                    <text fg={text}>{line("No Fleet board in this workspace")}</text>
                    <text fg={muted}>{line(root())}</text>
                    <text fg={muted}>{line("Fleet is not initialized here.")}</text>
                    <text fg={muted}>{line("Run /fleet init to create a board.")}</text>
                    <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
                        [ check again ]
                    </text>
                    <text fg={muted} onMouseDown={props.onClose}>
                        [ close ]
                    </text>
                </box>
            </Show>

            <Show when={!board().fleetMissing}>
                <box flexDirection="row" gap={2} flexWrap="wrap" flexShrink={0}>
                    <text fg={accent} onMouseDown={() => void controller.tick()}>
                        [ tick ]
                    </text>
                    <text fg={muted} onMouseDown={() => void controller.togglePause()}>
                        {board().status?.paused ? "[ resume ]" : "[ pause ]"}
                    </text>
                    <text fg={accent} onMouseDown={() => void controller.restartLoop()}>
                        [ restart loop ]
                    </text>
                    <Show when={board().loop?.session}>
                        <text fg={muted} onMouseDown={openLoop}>
                            {line(`Fleet loop${board().loop?.running ? " (running)" : ""}  [ open ]`)}
                        </text>
                    </Show>
                    <Show when={orchestrator()}>
                        <text fg={muted} onMouseDown={openOrchestrator}>
                            {line(
                                `${board().loop?.session === currentSession() ? "Return to orchestrator" : "Open orchestrator"}  [ open ]`,
                            )}
                        </text>
                    </Show>
                </box>

                <Show when={board().loading}>
                    <text fg={muted}>loading…</text>
                </Show>

                <Show when={board().error}>
                    {(error) => (
                        <box flexDirection="row" gap={1} flexWrap="wrap">
                            <text fg={errorColor}>{line(error(), errorWidth())}</text>
                            <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
                                {retryLabel}
                            </text>
                        </box>
                    )}
                </Show>

                <Show when={sortWarning()}>{(warning) => <text fg={warningColor}>{line(warning())}</text>}</Show>

                <Show when={board().detail}>
                    <box flexDirection="column" gap={1} flexGrow={1} minHeight={0}>
                        <DetailView
                            task={board().detail!}
                            width={contentWidth()}
                            selectedAttachmentId={selectedAttachment()?.id}
                            onOpen={(id) => void controller.openTask({ id })}
                            onScrollRef={setDetailScroller}
                            onAttachment={attachmentHandler}
                        />
                        <text fg={muted} flexShrink={0}>
                            {line(
                                "esc / backspace / b back · ↑↓ scroll · a actions · [ ] select attachment · u add · o open · x remove · wheel scroll",
                            )}
                        </text>
                    </box>
                </Show>

                <Show when={!board().detail}>
                    <Show when={board().status && props.viewMode === "panel"}>
                        <Show
                            when={compactPanel()}
                            fallback={
                                <box flexDirection="column" flexShrink={0}>
                                    <text fg={text}>{line(wipLine(wip()))}</text>
                                    <text fg={text}>{line(distributionLine(counts()))}</text>
                                    <For each={LANES.filter((item) => item.id !== "all" && item.id !== "archived")}>
                                        {(item) => (
                                            <text fg={muted}>
                                                {line(laneRow(item.title, laneCount()[item.id], maxLane()))}
                                            </text>
                                        )}
                                    </For>
                                    <text fg={muted}>{line(throughputLine(metrics()))}</text>
                                    <text fg={muted}>{line(quotaView(board().quota))}</text>
                                    <text fg={muted}>{line(syncDetails().summary)}</text>
                                    <text fg={muted}>{line(capacityLine(board().status))}</text>
                                    <text fg={tickColor()}>{line(needsTickLine(board().status))}</text>
                                    <Show when={board().loop || board().loopState}>
                                        <text fg={muted}>{line(loopLine(loopDetails()))}</text>
                                    </Show>
                                    <Show when={Object.keys(blockedReasons()).length > 0}>
                                        <text fg={muted}>blocked reasons</text>
                                        <For each={Object.entries(blockedReasons())}>
                                            {([reason, amount]) => (
                                                <text fg={muted}>{line(blockedRow(reason, amount, maxBlocked()))}</text>
                                            )}
                                        </For>
                                    </Show>
                                </box>
                            }
                        >
                            <box flexDirection="column" flexShrink={0}>
                                <text fg={text}>{line(wipLine(wip()))}</text>
                                <text fg={tickColor()}>{line(needsTickLine(board().status))}</text>
                            </box>
                        </Show>
                    </Show>

                    <Show when={board().status && props.viewMode === "popup"}>
                        <text fg={text}>{line(popupBoardLine(wip(), counts()))}</text>
                    </Show>

                    <box flexDirection="row" gap={1} flexWrap="wrap" flexShrink={0}>
                        <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
                            [ refresh ]
                        </text>
                        <text
                            fg={muted}
                            onMouseUp={() => {
                                const task = currentTask()
                                if (task) void panel.actOn(task)
                            }}
                        >
                            [ actions ]
                        </text>
                        <text fg={muted} onMouseUp={() => void panel.filter()}>
                            {line(`[ filter${board().query ? `: ${truncate(board().query, 24)}` : ""} ]`)}
                        </text>
                        <text fg={muted} onMouseUp={() => void panel.boardTags()}>
                            {line(`[ tags${tagFilterLabel(board().tagFilters)} ]`)}
                        </text>
                        <text
                            fg={muted}
                            onMouseUp={() => {
                                logRecord(uiActionRecord("fleet_actions"))
                                void chooseFleetCommand(api(), currentTask(), "tui", () => controller.refresh())
                            }}
                        >
                            [ fleet actions ]
                        </text>
                        <text fg={muted} onMouseDown={toggleSync}>
                            {`[ ${sortLinkLabel(sortState().sync)} ]`}
                        </text>
                    </box>

                    <Show when={(deliveryPending()?.length ?? 0) > 0}>
                        <For each={deliveryPending()}>
                            {(item) => {
                                const stack = deliveryStack(item)
                                return (
                                    <text fg={muted}>
                                        {line(
                                            `CI ${item.id} ${truncate(item.title, 42)}  ${deliveryBar(item, 8)}  review ${item.review_state ?? "?"}  ${item.mergeable ?? ""}${stack ? `  ${stack}` : ""}`,
                                        )}
                                    </text>
                                )
                            }}
                        </For>
                    </Show>

                    <BoardColumns
                        viewMode={props.viewMode}
                        tasks={board().tasks}
                        query={board().query}
                        tagFilters={board().tagFilters}
                        selectedId={board().selectedId}
                        focusLane={board().lane}
                        sorts={sortState().columns}
                        onFocusLane={(id) => controller.setLane(id)}
                        onSort={(id) => void chooseSort(id)}
                        onToggleDirection={toggleSortDirection}
                        onOpen={(task) => {
                            void controller.openFromColumn(task)
                        }}
                    />

                    <box flexDirection="row" gap={2} flexWrap="wrap" flexShrink={0}>
                        <For each={footerHintLines(props.viewMode)}>
                            {(hint) => <text fg={weak}>{line(hint)}</text>}
                        </For>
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
    tagFilters: TagFilters
    selectedId: string | null
    viewMode: ViewMode
    focusLane: LaneId
    sorts: ColumnSorts
    onFocusLane: (lane: LaneId) => void
    onSort: (lane: LaneId) => void
    onToggleDirection: (lane: LaneId) => void
    onOpen: (task: BoardTask) => void
}) {
    const ctx = usePlugin()
    const tokens = resolveTuiTheme(ctx.theme)
    const text = tokens.text
    const weak = tokens.weak
    const muted = tokens.muted
    const accent = tokens.accent
    const [scroller, setScroller] = createSignal<ScrollBoxRenderable | undefined>(undefined)
    const topologyRank = createMemo(() =>
        topologicalSortActive(props.sorts) ? topologicalRank(props.tasks) : undefined,
    )

    createEffect(() => {
        const element = scroller()!
        const index = BOARD_LANES.findIndex((item) => item.id === props.focusLane)
        const left = columnScrollLeft(index, Number(element.width ?? 80), Number(element.scrollLeft ?? 0))
        if (left !== undefined) element.scrollLeft = left
        const selected = props.tasks.find((item) => item.id === props.selectedId)
        const lane = selected ? sortLaneFor("all", selected) : undefined
        if (!lane) return
        const items = laneTasksFor(props.tasks, lane, props.query, props.sorts, props.tagFilters, topologyRank())
        const top = selectedCardScrollTop(
            items,
            props.selectedId,
            scrollViewportHeight(element),
            Number(element.scrollTop ?? 0),
        )
        if (top !== undefined) element.scrollTop = top
    })

    return (
        <scrollbox
            flexGrow={1}
            flexBasis={popupBoardBasis(props.viewMode)}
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
                        const sort = () => columnSort(props.sorts, lane.id)
                        const items = () =>
                            laneTasksFor(
                                props.tasks,
                                lane.id,
                                props.query,
                                props.sorts,
                                props.tagFilters,
                                topologyRank(),
                            )
                        return (
                            <box
                                flexDirection="column"
                                width={LANE_WIDTH}
                                flexShrink={0}
                                paddingLeft={1}
                                paddingRight={1}
                            >
                                <box flexDirection="row" justifyContent="space-between">
                                    <text
                                        fg={props.focusLane === lane.id ? accent : text}
                                        attributes={TextAttributes.BOLD}
                                        onMouseDown={() => props.onFocusLane(lane.id)}
                                    >
                                        {lane.title}
                                    </text>
                                    <box flexDirection="row" gap={1}>
                                        <Show when={sort()}>
                                            {(current) => (
                                                <Show when={current().key !== "topological"}>
                                                    <text
                                                        fg={accent}
                                                        onMouseDown={() => props.onToggleDirection(lane.id)}
                                                    >
                                                        {directionHint(current().direction)}
                                                    </text>
                                                </Show>
                                            )}
                                        </Show>
                                        {/* Open the host dialog on release: a dialog opened
                                            on press receives the matching release and dismisses. */}
                                        <text fg={muted} onMouseUp={() => props.onSort(lane.id)}>
                                            {sort() ? sortKeyLabel(sort()!.key) : "Sort"}
                                        </text>
                                        <text fg={muted}>{items().length}</text>
                                    </box>
                                </box>
                                <Show when={items().length === 0}>
                                    <text fg={muted}>—</text>
                                </Show>
                                <For each={items()}>
                                    {(task) => {
                                        const selected = () => props.selectedId === task.id
                                        const titles = () => cardTitleLines(task)
                                        const titleWidth = () => cardTitleIndent(task.id)
                                        const reference = () => fitLine(referenceFor(task), CARD_TEXT_WIDTH)
                                        const tagLine = () => tagChipLine(taskTags(task), CARD_TEXT_WIDTH)
                                        const role = () => statusRole(task.status)
                                        const glyphColor = () =>
                                            selected() ? tokens.onSelection[role()] : tokens[role()]
                                        return (
                                            <box
                                                flexDirection="column"
                                                width={LANE_WIDTH - 2}
                                                flexShrink={0}
                                                backgroundColor={selected() ? tokens.selection : undefined}
                                                marginBottom={1}
                                                onMouseDown={() => props.onOpen(task)}
                                            >
                                                <box flexDirection="row">
                                                    <text fg={selected() ? tokens.onSelection.accent : muted}>
                                                        {selected() ? `${SELECTION_GUTTER} ` : "  "}
                                                    </text>
                                                    <text fg={glyphColor()}>{`${statusGlyph(task.status)} `}</text>
                                                    <text fg={selected() ? tokens.onSelection.accent : muted}>
                                                        {task.id}
                                                    </text>
                                                    <text
                                                        fg={selected() ? tokens.onSelection.text : weak}
                                                        attributes={TextAttributes.BOLD}
                                                    >
                                                        {`  ${titles()[0]}`}
                                                    </text>
                                                </box>
                                                <For each={titles().slice(1)}>
                                                    {(titleLine) => (
                                                        <text
                                                            fg={selected() ? tokens.onSelection.text : weak}
                                                            attributes={TextAttributes.BOLD}
                                                        >
                                                            {`${" ".repeat(titleWidth())}${titleLine}`}
                                                        </text>
                                                    )}
                                                </For>
                                                <text fg={selected() ? tokens.onSelection.muted : muted}>
                                                    {`  ${fitLine(taskCardMeta(task), CARD_TEXT_WIDTH)}`}
                                                </text>
                                                <Show when={tagLine()}>
                                                    <text fg={selected() ? tokens.onSelection.accent : accent}>
                                                        {`  ${tagLine()}`}
                                                    </text>
                                                </Show>
                                                <Show when={reference()}>
                                                    <text fg={selected() ? tokens.onSelection.accent : accent}>
                                                        {`  ${reference()}`}
                                                    </text>
                                                </Show>
                                                <text
                                                    fg={
                                                        task.blocked_reason
                                                            ? selected()
                                                                ? tokens.onSelection.danger
                                                                : tokens.danger
                                                            : selected()
                                                              ? tokens.onSelection.muted
                                                              : muted
                                                    }
                                                >
                                                    {`  ${fitLine(taskFlagLine(task), CARD_TEXT_WIDTH)}`}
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

export function DetailView(props: {
    task: BoardTask & AttachmentTask
    width: number
    selectedAttachmentId?: string
    onOpen: (id: string) => void
    onScrollRef?: (element: ScrollBoxRenderable) => void
    onAttachment: (action: "add" | "open" | "remove", attachment?: AttachmentMetadata) => Promise<void> | void
}) {
    const ctx = usePlugin()
    const task = () => props.task
    const tokens = resolveTuiTheme(ctx.theme)
    const text = tokens.text
    const muted = tokens.muted
    const accent = tokens.accent
    const errorColor = tokens.danger
    const successColor = tokens.success
    const riskColor = () =>
        riskToneColor(task().risk, {
            danger: errorColor,
            info: accent,
            success: successColor,
            neutral: tokens.muted,
        })
    // Detail rows are single display lines. Fit them to the panel width minus
    // the scrollbox's right padding so the longest row cannot touch the
    // scrollbar gutter.
    const fit = (value: string) => fitLine(value, props.width - 1)
    // The blocked reason keeps its authored line breaks but each row is
    // bounded, so its intentional multi-line rendering cannot overflow.
    const fitMultiline = (value: string) =>
        value
            .split(/\r?\n/)
            .map((part) => fit(part))
            .join("\n")
    const section = (id: (typeof TASK_DETAIL_SECTIONS)[number]["id"]) =>
        TASK_DETAIL_SECTIONS.find((item) => item.id === id)!.title
    const sectionTitle = (title: string) => fit(sectionHeading(title))
    const has = (id: (typeof TASK_DETAIL_SECTIONS)[number]["id"]) => detailSectionIds(task()).includes(id)
    const delivery = () => deliveryView(task().delivery)
    const children = () => task().children ?? []
    const reviews = () => task().reviews ?? []
    const verifications = () => task().verifications ?? []
    const events = () => task().events ?? []
    const attachments = () => task().attachments ?? []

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
                    <For each={detailHeaderLines(task(), props.width - 1)}>
                        {(line) => (
                            <text fg={text} attributes={TextAttributes.BOLD}>
                                {fit(line)}
                            </text>
                        )}
                    </For>
                    <text fg={tokens[statusRole(task().status)]}>
                        {`${statusGlyph(task().status)} ${fit(detailStatusLine(task()))}`}
                    </text>

                    <Show when={has("metadata")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("metadata"))}
                        </text>
                        <For each={detailMetaGroups(task(), task().id)}>
                            {(group) => (
                                <box flexDirection="column">
                                    <text fg={muted}>{fit(sectionHeading(group.title))}</text>
                                    <For each={group.rows}>
                                        {(row) => (
                                            <Show
                                                when={row.linkId}
                                                fallback={
                                                    <text fg={row.id === "risk" ? riskColor() : text}>
                                                        {fit(metadataRow(row.label, row.value))}
                                                    </text>
                                                }
                                            >
                                                <text fg={accent} onMouseDown={() => props.onOpen(row.linkId)}>
                                                    {fit(fieldRow(row.label, `${row.value} [ open ]`))}
                                                </text>
                                            </Show>
                                        )}
                                    </For>
                                </box>
                            )}
                        </For>
                    </Show>

                    <text fg={text} attributes={TextAttributes.BOLD}>
                        {sectionTitle(`Attachments (${attachmentCount(task())})`)}
                    </text>
                    <Show when={attachments().length > 0} fallback={<text fg={muted}>{"  no attachments"}</text>}>
                        <For each={attachments()}>
                            {(attachment) => {
                                const selected = () => props.selectedAttachmentId === attachment.id
                                return (
                                    <box flexDirection="column">
                                        <text fg={selected() ? accent : text}>
                                            {fit(attachmentLine(attachment, selected()))}
                                        </text>
                                        <text fg={muted}>{fit(`  ${attachment.storage_path}`)}</text>
                                        <box flexDirection="row" gap={1}>
                                            <text
                                                fg={accent}
                                                onMouseDown={() => void props.onAttachment("open", attachment)}
                                            >
                                                {"  [ open ]"}
                                            </text>
                                            {/* Open the host dialog on release so its matching mouseup cannot dismiss it. */}
                                            <text
                                                fg={errorColor}
                                                onMouseUp={() => void props.onAttachment("remove", attachment)}
                                            >
                                                {"[ remove ]"}
                                            </text>
                                        </box>
                                    </box>
                                )
                            }}
                        </For>
                    </Show>
                    {/* Open the host dialog on release so its matching mouseup cannot dismiss it. */}
                    <text fg={accent} onMouseUp={() => void props.onAttachment("add")}>
                        {"  [ add attachment ]"}
                    </text>

                    <Show when={has("blocked")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("blocked"))}
                        </text>
                        <text fg={errorColor}>{fitMultiline(`  ${task().blocked_reason}`)}</text>
                    </Show>

                    <Show when={has("acceptance")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("acceptance"))}
                        </text>
                        <MarkdownView text={task().acceptance!} />
                    </Show>
                    <Show when={has("checkpoint")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("checkpoint"))}
                        </text>
                        <MarkdownView text={task().checkpoint!} />
                    </Show>
                    <Show when={has("description")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("description"))}
                        </text>
                        <MarkdownView text={task().body!} />
                    </Show>

                    <Show when={has("dependencies")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("dependencies"))}
                        </text>
                        <For each={task().deps}>
                            {(id) => (
                                <text fg={accent} onMouseDown={() => props.onOpen(id)}>
                                    {fit(`  ${id} [ open ]`)}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={children().length > 0}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("children"))}
                        </text>
                        <For each={children()}>
                            {(child) => (
                                <text fg={accent} onMouseDown={() => props.onOpen(child.id)}>
                                    {fit(childLine(child))}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={reviews().length > 0}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("reviews"))}
                        </text>
                        <For each={reviews()}>{(item) => <text fg={muted}>{fit(reviewLine(item))}</text>}</For>
                    </Show>

                    <Show when={verifications().length > 0}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("verification"))}
                        </text>
                        <For each={verifications()}>
                            {(item) => <text fg={muted}>{fit(verificationLine(item))}</text>}
                        </For>
                    </Show>

                    <Show when={has("delivery")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("delivery"))}
                        </text>
                        <text fg={muted}>{fit(`  ${delivery()?.summary}`)}</text>
                        <text fg={muted}>{fit(`  ${delivery()?.bar}  ${delivery()?.url}`)}</text>
                        <text fg={muted}>
                            {fit(`  ${delivery()?.checks} · review ${delivery()?.review} · merge ${delivery()?.merge}`)}
                        </text>
                        <Show when={delivery()?.stack}>
                            <text fg={muted}>{fit(`  ${delivery()?.stack}`)}</text>
                        </Show>
                    </Show>

                    <Show when={has("sync")}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("sync"))}
                        </text>
                        <text fg={muted}>{fit(`  ${task().sync_reference}`)}</text>
                    </Show>

                    <Show when={events().length > 0}>
                        <text fg={text} attributes={TextAttributes.BOLD}>
                            {sectionTitle(section("events"))}
                        </text>
                        <For each={events().slice(-12)}>{(item) => <text fg={muted}>{fit(eventLine(item))}</text>}</For>
                    </Show>
                </box>
            </scrollbox>
        </box>
    )
}

function MarkdownView(props: { text: string }) {
    const ctx = usePlugin()
    const tokens = resolveTuiTheme(ctx.theme)
    const text = tokens.text
    const muted = tokens.muted
    return (
        <For each={parseMarkdown(props.text)}>
            {(block) => {
                const view = markdownBlockView(block)
                return (
                    <text
                        fg={view.tone === "code" ? muted : text}
                        attributes={view.tone === "heading" ? TextAttributes.BOLD : undefined}
                    >
                        {view.text}
                    </text>
                )
            }}
        </For>
    )
}
