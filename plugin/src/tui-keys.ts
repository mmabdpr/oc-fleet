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
            enabled: helpEnabled,
            run: actions.help,
        },
    ]
}

export type DetailCommandPorts = {
    back(): void
    actions(): void
    scroll(delta: number): void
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
    ]
}

export type BoardCommandPorts = {
    moveTask(delta: number): void
    moveLane(delta: number): void
    open(): void
    actions(): void
    refresh(): void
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
            id: "oc-fleet.board.filter",
            title: "Fleet: Filter tasks",
            group: "Fleet",
            bind: "/",
            run: ports.filter,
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
