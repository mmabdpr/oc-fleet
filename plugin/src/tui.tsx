/** @jsxImportSource @opentui/solid */
import { For, Show, createEffect, createSignal, onCleanup, onMount } from "solid-js"
import { spawn } from "node:child_process"
import { readFile, stat } from "node:fs/promises"
import { basename } from "node:path"
import type { ScrollBoxRenderable } from "@opentui/core"
import { Plugin, usePlugin } from "@opencode/plugin/tui"
import { FleetRpc } from "./rpc"
import { engineFor } from "./engine"
import { versionLabel } from "./version-label"
import type { BoardTask, LoopInfo } from "./tui-types"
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
    type LaneId,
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
    attachmentCount,
    attachmentSize,
    deliveryStack,
    deliveryView,
    detailMeta,
    detailSectionIds,
    loopView,
    quotaView,
    statsView,
    syncView,
    TASK_DETAIL_SECTIONS,
} from "./ui-model"
import type { AttachmentMetadata, AttachmentTask } from "./ui-model"
import {
    BOARD_LANES,
    PANEL,
    createActionApi,
    createBoardController,
    createDialogTracker,
    createFleetActions,
    referenceFor,
    selectedTaskFor,
    type EnsureResult,
    type PauseResult,
    type TickResult,
    type ViewMode,
} from "./tui-controller"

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
        const [view, setView] = ctx.storage.store<{ mode: ViewMode }>("oc-fleet-tui-view", {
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

        const toast = (text: string, variant: "info" | "success" | "warning" | "error" = "success") => {
            ctx.ui.toast.show({ message: text, variant })
        }
        const routeSession = () => {
            const route = ctx.ui.router.current()
            return route.type === "session" ? String(route.sessionID) : undefined
        }

        const actions = createFleetActions({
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
            logError: (text) => console.error(text),
            currentSession: routeSession,
            focusSession: (sessionID) => ctx.ui.tabs.focus(sessionID),
            navigateSession: (sessionID) => ctx.ui.router.navigate({ type: "session", sessionID }),
            call,
            initDirect: async () => {
                await engineFor(root()).call("init", {}, root())
            },
            ensure: async () => (await rpc().ensure({ root: root() }, { location: location() })) as EnsureResult,
            loop: async () => (await rpc().loop({ root: root() }, { location: location() })) as LoopInfo,
            tick: async (input) =>
                (await rpc().tick({ root: root(), ...input }, { location: location() })) as TickResult,
            pause: async () => (await rpc().pause({ root: root() }, { location: location() })) as PauseResult,
            resume: async () => rpc().resume({ root: root() }, { location: location() }),
            inboxList: async (sessionID) =>
                (await ctx.client.session.inbox.list({ sessionID })).map((item) =>
                    item.type === "user" ? { id: item.id, text: item.payload.text } : { id: item.id },
                ),
            inboxCancel: (sessionID, inboxID) => ctx.client.session.inbox.cancel({ sessionID, inboxID }),
        })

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
            commands: [
                {
                    id: "oc-fleet.open",
                    title: "Fleet: Open board",
                    description: "Show the kanban board in a session panel",
                    group: "Fleet",
                    palette: true,
                    slash: { name: "fleet", arguments: true },
                    run: async (input) => {
                        await actions.handleArgument(input)
                    },
                },
                {
                    id: "oc-fleet.view",
                    title: "Fleet: Toggle board view",
                    description: "Switch between a centered popup and the side panel",
                    group: "Fleet",
                    palette: true,
                    run: actions.toggleView,
                },
                {
                    id: "oc-fleet.add",
                    title: "Fleet: Add task",
                    group: "Fleet",
                    palette: true,
                    run: actions.add,
                },
                {
                    id: "oc-fleet.run",
                    title: "Fleet: Run tick",
                    group: "Fleet",
                    palette: true,
                    run: actions.run,
                },
                {
                    id: "oc-fleet.loop",
                    title: "Fleet: Open loop session",
                    group: "Fleet",
                    palette: true,
                    run: actions.openLoop,
                },
                {
                    id: "oc-fleet.pause",
                    title: "Fleet: Pause auto ticks",
                    group: "Fleet",
                    palette: true,
                    run: actions.pause,
                },
                {
                    id: "oc-fleet.resume",
                    title: "Fleet: Resume auto ticks",
                    group: "Fleet",
                    palette: true,
                    run: actions.resume,
                },
                {
                    id: "oc-fleet.rules",
                    title: "Fleet: Project rules",
                    group: "Fleet",
                    palette: true,
                    run: actions.rules,
                },
                {
                    id: "oc-fleet.maintenance",
                    title: "Fleet: Maintenance",
                    group: "Fleet",
                    palette: true,
                    run: actions.maintenance,
                },
                {
                    id: "oc-fleet.sync",
                    title: "Fleet: Board sync",
                    group: "Fleet",
                    palette: true,
                    run: actions.sync,
                },
                {
                    id: "oc-fleet.remember",
                    title: "Fleet: Remember a rule",
                    group: "Fleet",
                    palette: true,
                    run: actions.remember,
                },
                {
                    id: "oc-fleet.task",
                    title: "Fleet: Task actions",
                    group: "Fleet",
                    palette: true,
                    run: actions.task,
                },
                {
                    id: "oc-fleet.init",
                    title: "Fleet: Initialize project",
                    group: "Fleet",
                    palette: true,
                    run: actions.init,
                },
                {
                    id: "oc-fleet.help",
                    title: "Fleet: TUI help",
                    group: "Fleet",
                    palette: true,
                    bind: "f1",
                    enabled: () => !dialogOpen(),
                    run: actions.help,
                },
            ],
        }))
    },
})

function BoardPanel(props: {
    viewMode: ViewMode
    panelFocused: boolean
    onClose: () => void
    onToggleView: () => void
    onHelp?: () => void
}) {
    const ctx = usePlugin()
    const location = () => ctx.location ?? ctx.data.location.default()
    const root = () => location().directory
    const rpc = () => ctx.client.rpc(FleetRpc)
    const [detailScroller, setDetailScroller] = createSignal<ScrollBoxRenderable | undefined>(undefined)

    const call = async (method: string, params: Record<string, unknown> = {}) => {
        const response = (await rpc().call({ root: root(), method, params }, { location: location() })) as {
            result: unknown
        }
        return response.result
    }

    const toast = (text: string, variant: "info" | "success" | "warning" | "error" = "success") => {
        ctx.ui.toast.show({ message: text, variant })
    }
    const dialog = dialogTracker.wrap(ctx.ui.dialog)
    const api = () => createActionApi({ root, call, dialog, toast })

    const controller = createBoardController({
        call,
        ensure: async () => (await rpc().ensure({ root: root() }, { location: location() })) as EnsureResult,
        loop: async () => (await rpc().loop({ root: root() }, { location: location() })) as LoopInfo,
        tick: async (input) => (await rpc().tick({ root: root(), ...input }, { location: location() })) as TickResult,
        pause: async () => (await rpc().pause({ root: root() }, { location: location() })) as PauseResult,
        resume: async () => rpc().resume({ root: root() }, { location: location() }),
        toast,
        focusSession: (sessionID) => ctx.ui.tabs.focus(sessionID),
        navigateSession: (sessionID) => ctx.ui.router.navigate({ type: "session", sessionID }),
        currentSession: () => {
            const route = ctx.ui.router.current()
            return route.type === "session" ? String(route.sessionID) : undefined
        },
    })
    const [board, setBoard] = createSignal(controller.state())
    const unsubscribe = controller.subscribe((next) => setBoard(next))
    onCleanup(unsubscribe)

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
        // Start the board immediately. `call` starts the engine if needed; the
        // explicit ensure/version check is reserved for the manual Refresh action.
        void controller.refresh()
        const timer = setInterval(() => {
            if (!board().fleetMissing) void controller.refresh(false, true)
        }, 3000)
        onCleanup(() => clearInterval(timer))
    })

    const actOn = async (task: BoardTask) => {
        const action = await chooseTaskAction(api(), task)
        if (!action) return
        if (action === "show") {
            await controller.openTask(task)
            return
        }
        await runTaskAction(api(), task, action, async () => {
            await controller.refresh()
            const exists = board().tasks.find((item) => item.id === task.id)
            if (exists) await controller.openTask(exists)
            else controller.forgetDetail()
        })
    }

    const filter = async () => {
        const value = await dialog.prompt({
            title: "Filter tasks",
            placeholder: "id, title, owner, touch, or sync reference",
            value: board().query,
        })
        if (value === undefined) return
        controller.applyFilter(value)
    }

    const openBoardTask = () => {
        const task = controller.boardTask()
        if (task) void controller.openTask(task)
    }
    const actionsBoardTask = () => {
        const task = controller.boardTask()
        if (task) void actOn(task)
    }
    const scrollDetail = (delta: number) => {
        const scroller = detailScroller()!
        scroller.scrollTop = Math.max(0, scroller.scrollTop + delta)
    }

    ctx.keymap.layer(() => ({
        mode: "global",
        priority: 60,
        enabled: () => props.panelFocused && !dialogOpen() && board().detail !== null,
        commands: [
            {
                id: "oc-fleet.detail.back",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "escape",
                run: controller.closeDetail,
            },
            {
                id: "oc-fleet.detail.backspace",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "backspace",
                run: controller.closeDetail,
            },
            {
                id: "oc-fleet.detail.back-b",
                title: "Fleet: Back to board",
                group: "Fleet",
                bind: "b",
                run: controller.closeDetail,
            },
            {
                id: "oc-fleet.detail.actions",
                title: "Fleet: Task actions",
                group: "Fleet",
                bind: "a",
                run: () => {
                    void actOn(board().detail!)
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
        enabled: () => props.panelFocused && !dialogOpen() && board().detail === null,
        commands: [
            {
                id: "oc-fleet.board.up",
                title: "Fleet: Previous task",
                group: "Fleet",
                bind: "up",
                run: () => controller.moveTask(-1),
            },
            {
                id: "oc-fleet.board.down",
                title: "Fleet: Next task",
                group: "Fleet",
                bind: "down",
                run: () => controller.moveTask(1),
            },
            {
                id: "oc-fleet.board.left",
                title: "Fleet: Previous lane",
                group: "Fleet",
                bind: "left",
                run: () => controller.moveLane(-1),
            },
            {
                id: "oc-fleet.board.right",
                title: "Fleet: Next lane",
                group: "Fleet",
                bind: "right",
                run: () => controller.moveLane(1),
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
                run: () => void controller.ensureAndRefresh(),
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

    const counts = () => board().status!.counts
    const laneCount = () => laneCounts(board().tasks)
    const selectedTask = () => selectedTaskFor(board().tasks, board().query, board().selectedId)
    const currentTask = () => selectedTask()
    const wip = () => board().status?.wip
    const deliveryPending = () => board().status?.delivery_pending
    const blockedReasons = () => board().stats?.blocked_reasons ?? {}
    const metrics = () => statsView(board().stats)
    const loopDetails = () => loopView(board().loop, board().loopState)
    const syncDetails = () => syncView(board().sync ?? undefined)
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const accent = ctx.theme.text.feedback?.info?.base ?? ctx.theme.text.base
    const errorColor = ctx.theme.text.feedback?.error?.base ?? muted
    const warningColor = ctx.theme.text.feedback?.warning?.base ?? muted
    const successColor = ctx.theme.text.feedback?.success?.base ?? muted
    const maxLane = () => Math.max(1, ...LANES.map((item) => laneCount()[item.id]))
    const maxBlocked = () => Math.max(1, ...Object.values(blockedReasons()))

    const openLoop = () => controller.openLoop()
    const currentSession = () => controller.currentSession()
    // Track the board signal so the affordance appears once the async loop load lands.
    const coordinator = () => (board().loop ? controller.coordinator() : undefined)
    const openCoordinator = () => controller.openCoordinator()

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
                <Show when={board().detail}>
                    <text fg={accent} onMouseDown={controller.closeDetail}>
                        [ ← back ]
                    </text>
                    <text
                        fg={muted}
                        onMouseDown={() => {
                            void actOn(board().detail!)
                        }}
                    >
                        [ actions ]
                    </text>
                </Show>
                <text fg={muted}>
                    {board().status?.paused
                        ? `PAUSED${board().status?.paused_reason ? ` · ${board().status?.paused_reason}` : ""}  `
                        : ""}
                    {board().status?.root ?? root()}
                </text>
            </box>

            <Show when={board().status && props.viewMode === "panel"}>
                <text fg={muted}>{versionLabel(board().status)}</text>
            </Show>

            <Show when={board().fleetMissing}>
                <box flexDirection="column" gap={1} paddingTop={1}>
                    <text fg={text}>No Fleet board in this workspace</text>
                    <text fg={muted}>{root()}</text>
                    <text fg={muted}>Fleet is not initialized here. Run /fleet init to create a board.</text>
                    <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
                        [ check again ]
                    </text>
                    <text fg={muted} onMouseDown={props.onClose}>
                        [ close ]
                    </text>
                </box>
            </Show>

            <Show when={!board().fleetMissing}>
                <box flexDirection="row" gap={2} flexWrap="wrap">
                    <text fg={accent} onMouseDown={() => void controller.tick()}>
                        [ tick ]
                    </text>
                    <text fg={muted} onMouseDown={() => void controller.togglePause()}>
                        {board().status?.paused ? "[ resume ]" : "[ pause ]"}
                    </text>
                    <Show when={board().loop?.session}>
                        <text fg={muted} onMouseDown={openLoop}>
                            {`Fleet loop${board().loop?.running ? " (running)" : ""}  [ open ]`}
                        </text>
                    </Show>
                    <Show when={coordinator()}>
                        <text fg={muted} onMouseDown={openCoordinator}>
                            {`${board().loop?.session === currentSession() ? "Return to coordinator" : "Open coordinator"}  [ open ]`}
                        </text>
                    </Show>
                </box>

                <Show when={board().loading}>
                    <text fg={muted}>loading…</text>
                </Show>

                <Show when={board().error}>
                    <box flexDirection="row" gap={1}>
                        <text fg={errorColor}>{board().error}</text>
                        <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
                            [ retry ]
                        </text>
                    </box>
                </Show>

                <Show when={board().detail}>
                    <box flexDirection="column" gap={1} flexGrow={1} minHeight={0}>
                        <DetailView
                            task={board().detail as BoardTask & AttachmentTask}
                            onOpen={(id) => void controller.openTask({ id })}
                            onScrollRef={setDetailScroller}
                            onAttachment={attachmentHandler}
                        />
                        <text fg={muted}>esc / backspace / b back · ↑↓ scroll · a actions · wheel scroll</text>
                    </box>
                </Show>

                <Show when={!board().detail}>
                    <Show when={board().status && props.viewMode === "panel"}>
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
                            <text fg={muted}>{quotaView(board().quota)}</text>
                            <text fg={muted}>{syncDetails().summary}</text>
                            <text fg={muted}>
                                {truncate(board().status?.capacity?.reason ?? "capacity unknown", 100)}
                            </text>
                            <text
                                fg={
                                    board().status?.paused
                                        ? successColor
                                        : board().status?.needs_tick
                                          ? warningColor
                                          : muted
                                }
                            >
                                {board().status?.paused
                                    ? `needs tick: suppressed (paused${board().status?.paused_reason ? `: ${board().status?.paused_reason}` : ""})${board().status?.paused_reason ? "" : board().status?.reasons?.length ? ` — ${board().status?.reasons?.join("; ")}` : ""}`
                                    : `needs tick: ${board().status?.needs_tick ? "yes" : "no"}${board().status?.reasons?.length ? ` — ${board().status?.reasons?.join("; ")}` : ""}`}
                            </text>
                            <Show when={board().loop || board().loopState}>
                                <text fg={muted}>
                                    {`loop ${loopDetails().phase} · ticks ${loopDetails().ticks} · next ${formatWhen(loopDetails().next)} · failures ${loopDetails().failures} · backoff ${loopDetails().backoffSeconds}s${loopDetails().pausedReason ? ` · paused: ${loopDetails().pausedReason}` : ""}`}
                                </text>
                            </Show>
                            <Show when={Object.keys(blockedReasons()).length > 0}>
                                <text fg={muted}>blocked reasons</text>
                                <For each={Object.entries(blockedReasons())}>
                                    {([reason, amount]) => (
                                        <text
                                            fg={muted}
                                        >{`  ${bar(amount, maxBlocked(), 8)} ${amount}  ${truncate(reason, 80)}`}</text>
                                    )}
                                </For>
                            </Show>
                        </box>
                    </Show>

                    <Show when={board().status && props.viewMode === "popup"}>
                        <text fg={text}>
                            {`WIP ${wip()?.doing ?? 0}/${wip()?.max ?? 0} · ready ${counts().ready ?? 0} · review ${counts().review ?? 0} · blocked ${counts().blocked ?? 0} · done ${counts().done ?? 0}`}
                        </text>
                    </Show>

                    <box flexDirection="row" gap={1} flexWrap="wrap">
                        <text fg={accent} onMouseDown={() => void controller.ensureAndRefresh()}>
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
                            [ filter{board().query ? `: ${truncate(board().query, 24)}` : ""} ]
                        </text>
                        <text
                            fg={muted}
                            onMouseDown={() =>
                                void chooseFleetCommand(api(), currentTask(), "tui", () => controller.refresh())
                            }
                        >
                            [ fleet actions ]
                        </text>
                    </box>

                    <Show when={(deliveryPending()?.length ?? 0) > 0}>
                        <For each={deliveryPending()}>
                            {(item) => {
                                const stack = deliveryStack(item)
                                return (
                                    <text fg={muted}>
                                        {`CI ${item.id} ${truncate(item.title, 42)}  ${deliveryBar(item, 8)}  review ${item.review_state ?? "?"}  ${item.mergeable ?? ""}${stack ? `  ${stack}` : ""}`}
                                    </text>
                                )
                            }}
                        </For>
                    </Show>

                    <BoardColumns
                        tasks={board().tasks}
                        query={board().query}
                        selectedId={board().selectedId}
                        focusLane={board().lane}
                        onFocusLane={(id) => controller.setLane(id)}
                        onOpen={(task) => {
                            void controller.openFromColumn(task)
                        }}
                    />

                    <box flexDirection="row" gap={2} flexWrap="wrap">
                        <text fg={muted}>
                            ↑↓ task · ←→ lane · enter open · a actions · r refresh · / filter · v view · esc close
                        </text>
                        <text fg={muted}>click also works · wheel scrolls · /fleet maintenance · /fleet boardsync</text>
                        <Show when={board().hasMore}>
                            <text fg={accent} onMouseDown={() => void controller.loadMore()}>
                                {board().loadingMore
                                    ? "[ loading more… ]"
                                    : `[ more · ${board().tasks.length} loaded ]`}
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

    createEffect(() => {
        const element = scroller()!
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
                                                <Show when={referenceFor(task)}>
                                                    <text fg={accent}>{referenceFor(task)}</text>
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

export function DetailView(props: {
    task: BoardTask & AttachmentTask
    onOpen: (id: string) => void
    onScrollRef?: (element: ScrollBoxRenderable) => void
    onAttachment?: (action: "add" | "open" | "remove", attachment?: AttachmentMetadata) => Promise<void> | void
}) {
    const ctx = usePlugin()
    const task = () => props.task
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const heading = ctx.theme.text.feedback?.info?.base ?? text
    const accent = ctx.theme.text.feedback?.info?.base ?? text
    const errorColor = ctx.theme.text.feedback?.error?.base ?? text
    const section = (id: (typeof TASK_DETAIL_SECTIONS)[number]["id"]) =>
        TASK_DETAIL_SECTIONS.find((item) => item.id === id)?.title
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

                    <text fg={heading}>{`Attachments (${attachmentCount(task())})`}</text>
                    <Show when={attachments().length > 0} fallback={<text fg={muted}>{"  no attachments"}</text>}>
                        <For each={attachments()}>
                            {(attachment) => (
                                <box flexDirection="column">
                                    <text fg={muted}>
                                        {`  ${attachment.display_name} · ${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`}
                                    </text>
                                    <text fg={muted}>{`  ${attachment.storage_path}`}</text>
                                    <box flexDirection="row" gap={1}>
                                        <text
                                            fg={accent}
                                            onMouseDown={() => void props.onAttachment?.("open", attachment)}
                                        >
                                            {"  [ open ]"}
                                        </text>
                                        <text
                                            fg={errorColor}
                                            onMouseDown={() => void props.onAttachment?.("remove", attachment)}
                                        >
                                            {"[ remove ]"}
                                        </text>
                                    </box>
                                </box>
                            )}
                        </For>
                    </Show>
                    <text fg={accent} onMouseDown={() => void props.onAttachment?.("add")}>
                        {"  [ add attachment ]"}
                    </text>

                    <Show when={has("blocked")}>
                        <text fg={heading}>{section("blocked")}</text>
                        <text fg={errorColor}>{`  ${task().blocked_reason}`}</text>
                    </Show>

                    <Show when={has("acceptance")}>
                        <text fg={heading}>{section("acceptance")}</text>
                        <MarkdownView text={task().acceptance!} />
                    </Show>
                    <Show when={has("checkpoint")}>
                        <text fg={heading}>{section("checkpoint")}</text>
                        <MarkdownView text={task().checkpoint!} />
                    </Show>
                    <Show when={has("description")}>
                        <text fg={heading}>{section("description")}</text>
                        <MarkdownView text={task().body!} />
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

                    <Show when={children().length > 0}>
                        <text fg={heading}>{section("children")}</text>
                        <For each={children()}>
                            {(child) => (
                                <text fg={accent} onMouseDown={() => props.onOpen(child.id)}>
                                    {`  ${child.id} ${truncate(child.title, 60)} · ${child.status} [ open ]`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={reviews().length > 0}>
                        <text fg={heading}>{section("reviews")}</text>
                        <For each={reviews()}>
                            {(item) => (
                                <text fg={muted}>
                                    {`  ${truncate(item.verdict, 18)} ${item.model_family} ${formatWhen(item.at)} · ${truncate(item.summary, 80)}`}
                                </text>
                            )}
                        </For>
                    </Show>

                    <Show when={verifications().length > 0}>
                        <text fg={heading}>{section("verification")}</text>
                        <For each={verifications()}>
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
                        <Show when={deliveryStack(task().delivery)}>
                            <text fg={muted}>{`  ${deliveryStack(task().delivery)}`}</text>
                        </Show>
                    </Show>

                    <Show when={has("sync")}>
                        <text fg={heading}>{section("sync")}</text>
                        <text fg={muted}>{`  ${task().sync_reference}`}</text>
                    </Show>

                    <Show when={events().length > 0}>
                        <text fg={heading}>{section("events")}</text>
                        <For each={events().slice(-12)}>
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

function MarkdownView(props: { text: string }) {
    const ctx = usePlugin()
    const text = ctx.theme.text.base
    const muted = ctx.theme.text.muted
    const heading = ctx.theme.text.feedback?.info?.base ?? text
    return (
        <For each={parseMarkdown(props.text)}>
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
