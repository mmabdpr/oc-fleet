/**
 * Desktop Psychoscript host adapter for the shared Settings workflow.
 *
 * This module binds the common Settings menu and loop restart toast mapper to
 * the Desktop dialog, toast, and query/command bridge ports. It maps labels,
 * defaults, cancellation, and RPC envelopes only; it never writes files or
 * reaches around the validated engine operations.
 */
import { createSettingsPort, settingsMenu } from "./settings-model.ts"
import { loopRestartToast as formatLoopRestartToast, type LoopRestartReply } from "./loop-restart.ts"
import type { ActionApi, SelectOption } from "./ui-actions.ts"

export type PsychoscriptSelectOption = { value: string; label: string; description?: string }
export type PsychoscriptSelectDialog = {
    title: string
    options: PsychoscriptSelectOption[]
    value?: string
}
export type PsychoscriptPromptDialog = { title: string; placeholder?: string; initial: string }
export type PsychoscriptConfirmDialog = { title: string; body: string; confirmLabel?: string }
export type PsychoscriptAlertDialog = { title: string; body: string }

export type PsychoscriptSettingsPorts = {
    root: string
    bridge: {
        query: { call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown> | unknown }
        command: { call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown> | unknown }
    }
    dialogs: {
        select(dialog: PsychoscriptSelectDialog): Promise<string | null | undefined> | string | null | undefined
        prompt(dialog: PsychoscriptPromptDialog): Promise<string | null | undefined> | string | null | undefined
        confirm(dialog: PsychoscriptConfirmDialog): Promise<boolean> | boolean
        alert(dialog: PsychoscriptAlertDialog): Promise<void> | void
    }
    notify(text: string, variant?: "default" | "success" | "error"): void
}

function resultOf(response: unknown): unknown {
    if (typeof response !== "object" || response === null) return undefined
    return (response as { result?: unknown }).result
}

async function callLane(
    lane: PsychoscriptSettingsPorts["bridge"]["query"],
    root: string,
    method: string,
    params?: Record<string, unknown>,
): Promise<unknown> {
    return resultOf(await lane.call(root, method, params ?? {}))
}

/** Bind the shared ActionApi contract onto the shipped Desktop bridge ports. */
export function createPsychoscriptSettingsApi(ports: PsychoscriptSettingsPorts): ActionApi {
    return {
        root: ports.root,
        async call(method, params) {
            if (method === "model_selections") {
                return (await callLane(ports.bridge.query, ports.root, method, params)) || {}
            }
            if (method === "set_model_selections") {
                return (await callLane(ports.bridge.command, ports.root, method, params)) || {}
            }
            if (method === "model_recover" || method === "loop_restart") {
                return await callLane(ports.bridge.command, ports.root, method, params)
            }
            throw new Error(`Unsupported Settings method: ${method}`)
        },
        async alert(title, message) {
            await ports.dialogs.alert({ title, body: message })
        },
        async confirm(title, message, options) {
            const dialog: PsychoscriptConfirmDialog = { title, body: message }
            if (options?.yes !== undefined) dialog.confirmLabel = options.yes
            return await ports.dialogs.confirm(dialog)
        },
        async prompt(title, options) {
            const dialog: PsychoscriptPromptDialog = { title, initial: options?.value ?? "" }
            if (options?.placeholder !== undefined) dialog.placeholder = options.placeholder
            const answer = await ports.dialogs.prompt(dialog)
            return typeof answer === "string" ? answer : undefined
        },
        async select<T>(title: string, options: readonly SelectOption<T>[], current?: T): Promise<T | undefined> {
            const mapped: PsychoscriptSelectOption[] = options.map((option) => {
                const entry: PsychoscriptSelectOption = { value: String(option.value), label: option.title }
                if (option.description !== undefined) entry.description = option.description
                return entry
            })
            const dialog: PsychoscriptSelectDialog = { title, options: mapped }
            if (current !== undefined) dialog.value = String(current)
            const choice = await ports.dialogs.select(dialog)
            return typeof choice === "string" ? (choice as T) : undefined
        },
        toast(message, variant) {
            ports.notify(message, variant === "success" || variant === "error" ? variant : "default")
        },
    }
}

/** Run the shared Settings menu through the Desktop host adapter. */
export function runPsychoscriptSettings(ports: PsychoscriptSettingsPorts): Promise<void> {
    const api = createPsychoscriptSettingsApi(ports)
    return settingsMenu(api, createSettingsPort(api))
}

/** Host-facing restart toast mapper that tolerates a missing reply from the Desktop bridge. */
export function loopRestartToast(reply: LoopRestartReply | null | undefined) {
    return formatLoopRestartToast(reply ?? {})
}

export { settingsMenu }
