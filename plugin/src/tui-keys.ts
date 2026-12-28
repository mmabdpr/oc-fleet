import type { FleetActions } from "./tui-controller.ts"

/**
 * Structural subset of the host keymap command shape. Keeping it local lets the
 * command tables be unit tested without importing the OpenCode runtime.
 */
export type TuiKeyCommand = {
    id: string
    title: string
    description?: string
    group: string
    palette?: true
    bind?: string
    slash?: { name: string; arguments: true }
    enabled?: () => boolean
    run: (input?: string) => void | Promise<void>
}

/** Palette commands registered by the plugin setup surface. */
export function globalCommands(actions: FleetActions, helpEnabled: () => boolean): TuiKeyCommand[] {
    return [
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
            id: "oc-fleet.restartLoop",
            title: "Fleet: Restart loop session",
            description: "Replace the Fleet loop and show the new session id",
            group: "Fleet",
            palette: true,
            run: actions.restartLoop,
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
            id: "oc-fleet.settings",
            title: "Fleet: Settings",
            group: "Fleet",
            palette: true,
            run: actions.settings,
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
            enabled: helpEnabled,
            run: actions.help,
        },
    ]
}

export type DetailCommandPorts = {
    back(): void
    actions(): void
    scroll(delta: number): void
    previousAttachment(): void
    nextAttachment(): void
    addAttachment(): void
    openAttachment(): void
    removeAttachment(): void
}

/** Keys active while a task detail is open. */
export function detailCommands(ports: DetailCommandPorts): TuiKeyCommand[] {
    return [
        {
            id: "oc-fleet.detail.back",
            title: "Fleet: Back to board",
            group: "Fleet",
            bind: "escape",
            run: ports.back,
        },
        {
            id: "oc-fleet.detail.backspace",
            title: "Fleet: Back to board",
            group: "Fleet",
            bind: "backspace",
            run: ports.back,
        },
        {
            id: "oc-fleet.detail.back-b",
            title: "Fleet: Back to board",
            group: "Fleet",
            bind: "b",
            run: ports.back,
        },
        {
            id: "oc-fleet.detail.actions",
            title: "Fleet: Task actions",
            group: "Fleet",
            bind: "a",
            run: ports.actions,
        },
        {
            id: "oc-fleet.detail.up",
            title: "Fleet: Scroll task up",
            group: "Fleet",
            bind: "up",
            run: () => ports.scroll(-1),
        },
        {
            id: "oc-fleet.detail.down",
            title: "Fleet: Scroll task down",
            group: "Fleet",
            bind: "down",
            run: () => ports.scroll(1),
        },
        {
            id: "oc-fleet.detail.pageup",
            title: "Fleet: Scroll task up a page",
            group: "Fleet",
            bind: "pageup",
            run: () => ports.scroll(-8),
        },
        {
            id: "oc-fleet.detail.pagedown",
            title: "Fleet: Scroll task down a page",
            group: "Fleet",
            bind: "pagedown",
            run: () => ports.scroll(8),
        },
        {
            id: "oc-fleet.detail.attachment-prev",
            title: "Fleet: Previous attachment",
            group: "Fleet",
            bind: "[",
            run: ports.previousAttachment,
        },
        {
            id: "oc-fleet.detail.attachment-next",
            title: "Fleet: Next attachment",
            group: "Fleet",
            bind: "]",
            run: ports.nextAttachment,
        },
        {
            id: "oc-fleet.detail.attachment-add",
            title: "Fleet: Add attachment",
            group: "Fleet",
            bind: "u",
            run: ports.addAttachment,
        },
        {
            id: "oc-fleet.detail.attachment-open",
            title: "Fleet: Open selected attachment",
            group: "Fleet",
            bind: "o",
            run: ports.openAttachment,
        },
        {
            id: "oc-fleet.detail.attachment-remove",
            title: "Fleet: Remove selected attachment",
            group: "Fleet",
            bind: "x",
            run: ports.removeAttachment,
        },
    ]
}

export type BoardCommandPorts = {
    moveTask(delta: number): void
    moveLane(delta: number): void
    open(): void
    actions(): void
    refresh(): void
    tick(): void
    togglePause(): void
    sort(): void
    direction(): void
    sync(): void
    loop(): void
    orchestrator(): void
    boardTags(): void
    laneTags(): void
    filter(): void
    close(): void
    toggleView(): void
    help(): void
}

/** Keys active while the board grid has focus. */
export function boardCommands(ports: BoardCommandPorts): TuiKeyCommand[] {
    return [
        {
            id: "oc-fleet.board.up",
            title: "Fleet: Previous task",
            group: "Fleet",
            bind: "up",
            run: () => ports.moveTask(-1),
        },
        {
            id: "oc-fleet.board.down",
            title: "Fleet: Next task",
            group: "Fleet",
            bind: "down",
            run: () => ports.moveTask(1),
        },
        {
            id: "oc-fleet.board.left",
            title: "Fleet: Previous lane",
            group: "Fleet",
            bind: "left",
            run: () => ports.moveLane(-1),
        },
        {
            id: "oc-fleet.board.right",
            title: "Fleet: Next lane",
            group: "Fleet",
            bind: "right",
            run: () => ports.moveLane(1),
        },
        {
            id: "oc-fleet.board.open",
            title: "Fleet: Open task",
            group: "Fleet",
            bind: "enter",
            run: ports.open,
        },
        {
            id: "oc-fleet.board.actions",
            title: "Fleet: Task actions",
            group: "Fleet",
            bind: "a",
            run: ports.actions,
        },
        {
            id: "oc-fleet.board.refresh",
            title: "Fleet: Refresh board",
            group: "Fleet",
            bind: "r",
            run: ports.refresh,
        },
        {
            id: "oc-fleet.board.tick",
            title: "Fleet: Run tick",
            group: "Fleet",
            bind: "t",
            run: ports.tick,
        },
        {
            id: "oc-fleet.board.pause",
            title: "Fleet: Pause or resume auto ticks",
            group: "Fleet",
            bind: "p",
            run: ports.togglePause,
        },
        {
            id: "oc-fleet.board.sort",
            title: "Fleet: Choose column sort",
            group: "Fleet",
            bind: "s",
            run: ports.sort,
        },
        {
            id: "oc-fleet.board.direction",
            title: "Fleet: Flip column sort direction",
            group: "Fleet",
            bind: "d",
            run: ports.direction,
        },
        {
            id: "oc-fleet.board.sync",
            title: "Fleet: Toggle link sorts",
            group: "Fleet",
            bind: "y",
            run: ports.sync,
        },
        {
            id: "oc-fleet.board.loop",
            title: "Fleet: Open loop session",
            group: "Fleet",
            bind: "l",
            run: ports.loop,
        },
        {
            id: "oc-fleet.board.coordinator",
            title: "Fleet: Open orchestrator",
            group: "Fleet",
            run: ports.orchestrator,
        },
        {
            id: "oc-fleet.board.orchestrator",
            title: "Fleet: Open orchestrator",
            group: "Fleet",
            bind: "c",
            run: ports.orchestrator,
        },
        {
            id: "oc-fleet.board.filter",
            title: "Fleet: Filter tasks",
            group: "Fleet",
            bind: "/",
            run: ports.filter,
        },
        {
            id: "oc-fleet.board.tags",
            title: "Fleet: Filter board by tags",
            group: "Fleet",
            bind: "g",
            run: ports.boardTags,
        },
        {
            id: "oc-fleet.board.lane-tags",
            title: "Fleet: Filter lane by tags",
            group: "Fleet",
            bind: "f",
            run: ports.laneTags,
        },
        {
            id: "oc-fleet.board.close",
            title: "Fleet: Close board",
            group: "Fleet",
            bind: "escape",
            run: ports.close,
        },
        {
            id: "oc-fleet.board.view",
            title: "Fleet: Toggle board view",
            group: "Fleet",
            bind: "v",
            run: ports.toggleView,
        },
        {
            id: "oc-fleet.board.help",
            title: "Fleet: Help",
            group: "Fleet",
            bind: "?",
            run: ports.help,
        },
    ]
}
