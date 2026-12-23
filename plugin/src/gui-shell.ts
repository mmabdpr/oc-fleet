import type { Context } from "@opencode/plugin/gui"
import type { FleetGui } from "./gui-ipc"

/** The narrow IPC bridge the GUI shell receives from the plugin entry point. */
export type GuiBridge = {
    call(input: { root: string; method: string; params?: Record<string, unknown> }): Promise<unknown>
    tick(input: { root: string; force?: boolean; parent?: string }): Promise<unknown>
    pause(input: { root: string }): Promise<unknown>
    resume(input: { root: string }): Promise<unknown>
    loop(input: { root: string }): Promise<unknown>
    restartLoop(input: { root: string; expectedSession?: string; parent?: string }): Promise<unknown>
}

/** The narrow host surface the JSX shell needs; the setup context and test doubles both provide it. */
export type ShellContext = {
    t(key: string): string
    main(token: typeof FleetGui): GuiBridge
    ui: Pick<Context["ui"], "Button" | "Dialog">
    dialogs: Pick<Context["dialogs"], "alert" | "prompt" | "select" | "confirm">
    toast: Pick<Context["toast"], "show">
    tabs: Pick<Context["tabs"], "open">
    desktop?: Pick<NonNullable<Context["desktop"]>, "reveal">
}
