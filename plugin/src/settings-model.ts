/**
 * Settings flow: choose the model and effort of every role.
 *
 * Pure view-model and save flow behind two injected ports. The read port
 * (`load`) never mutates. The write port (`save`) reaches the validated engine
 * command, which is the only writer of the fleet config; this module never
 * touches the config file itself. Model names exist only at runtime.
 */
import { loopRestartToast, type LoopRestartReply } from "./loop-restart.ts"
import type { ActionApi, SelectOption } from "./ui-actions.ts"

/** Roles that accept an effort level; every role accepts a model. */
export const EFFORT_ROLES: readonly string[] = ["primary", "secondary", "fallback", "architect"]

const OTHER_MODEL = "__other__"

export type SettingsConflict = { role?: string; model?: string; source_path?: string; error?: string }

export type SettingsRoleView = {
    role: string
    model?: string | null
    effort?: string | null
    source?: string
    conflicts?: SettingsConflict[]
}

/** The engine read model as it arrives over the wire. */
export type SettingsView = {
    roles?: SettingsRoleView[]
    conflicts?: SettingsConflict[]
    effort_levels?: string[]
    needs_recovery?: boolean
    recovery_hint?: string | null
}

export type SettingsSelection = {
    models?: Record<string, string>
    efforts?: Record<string, string>
}

export type SettingsPort = {
    /** Query: never mutates. */
    load(): Promise<SettingsView>
    /** Command: forwards to the validated engine operation exactly once. */
    save(selection: SettingsSelection): Promise<SettingsView>
    /** Command: apply configured models to the live Fleet loop. */
    recover(): Promise<unknown>
    /** Command: replace the live Fleet loop. */
    restart(): Promise<unknown>
}

export type SettingsState = {
    roles: Array<{
        role: string
        model: string | null
        effort: string | null
        supportsEffort: boolean
        conflicted: boolean
    }>
    conflicts: SettingsConflict[]
    effortLevels: string[]
    modelOptions: string[]
    needsRecovery: boolean
    recoveryHint: string | null
}

/** Wire the port to the plugin server through the host action API. */
export function createSettingsPort(api: ActionApi): SettingsPort {
    return {
        load: async () => (await api.call("model_selections")) as SettingsView,
        save: async (selection) => (await api.call("set_model_selections", { ...selection })) as SettingsView,
        recover: () => api.call("model_recover"),
        restart: () => api.call("loop_restart"),
    }
}

/** Derive the view-model. Model options are the models already selected for any role. */
export function deriveSettingsState(view: SettingsView): SettingsState {
    const roles = (view.roles ?? []).map((item) => ({
        role: item.role,
        model: item.model ?? null,
        effort: item.effort ?? null,
        supportsEffort: EFFORT_ROLES.includes(item.role),
        conflicted: (item.conflicts ?? []).length > 0,
    }))
    const modelOptions = [...new Set(roles.flatMap((item) => (item.model ? [item.model] : [])))].sort()
    return {
        roles,
        conflicts: view.conflicts ?? [],
        effortLevels: view.effort_levels ?? [],
        modelOptions,
        needsRecovery: view.needs_recovery === true,
        recoveryHint: view.recovery_hint ?? null,
    }
}

/** One line per role for the role dropdown. */
export function roleLabel(role: SettingsState["roles"][number]): string {
    const effort = role.supportsEffort ? ` · effort ${role.effort ?? "default"}` : ""
    return `${role.role}: ${role.model ?? "unset"}${effort}${role.conflicted ? " · override" : ""}`
}

/** The conflicts report shown above the role list. */
export function conflictLines(state: SettingsState): string[] {
    return state.conflicts.map((conflict) => {
        const file = conflict.source_path ?? "an unknown file"
        if (typeof conflict.error === "string") return `Could not read ${file}: ${conflict.error}`
        return `Global override for ${conflict.role ?? "a role"} (${conflict.model ?? "unknown model"}) in ${file} is ignored; the fleet config wins.`
    })
}

function reason(error: unknown): string {
    if (error instanceof Error) return error.message
    if (typeof error === "object" && error !== null && "message" in error) return String(error.message)
    return String(error)
}

async function pickModel(api: ActionApi, state: SettingsState, role: SettingsState["roles"][number]) {
    const options: SelectOption<string>[] = [
        ...state.modelOptions.map((value) => ({ value, title: value })),
        { value: OTHER_MODEL, title: "Other model…", description: "Type a provider/model reference" },
    ]
    const choice = await api.select(`Model for ${role.role}`, options, role.model ?? undefined)
    if (choice !== OTHER_MODEL) return choice
    return (
        await api.prompt(`Model for ${role.role}`, { placeholder: "provider/model", value: role.model ?? "" })
    )?.trim()
}

async function pickEffort(api: ActionApi, state: SettingsState, role: SettingsState["roles"][number]) {
    return api.select(
        `Effort for ${role.role}`,
        state.effortLevels.map((value) => ({ value, title: value })),
        role.effort ?? undefined,
    )
}

type FailureReply = { error?: unknown; action?: unknown; next_step?: unknown }

function replyRecord<T>(value: unknown): T | undefined {
    return typeof value === "object" && value !== null ? (value as T) : undefined
}

function failureText(label: string, reply: FailureReply | undefined): string {
    const record = reply ?? {}
    const error = typeof record.error === "string" ? record.error : ""
    const action = typeof record.action === "string" ? record.action : ""
    const detail = error || action || "unknown error"
    const nextStep = typeof record.next_step === "string" ? record.next_step : ""
    const next = nextStep ? ` ${nextStep}` : ""
    return `${label}: ${detail}.${next}`
}

/** Save through the port once; a rejection shows the engine reason and changes nothing. */
async function saveSelection(api: ActionApi, port: SettingsPort, selection: SettingsSelection): Promise<string | null> {
    try {
        const saved = deriveSettingsState(await port.save(selection))
        api.toast("Settings saved", "success")
        if (saved.needsRecovery) await offerRecovery(api, port, saved.recoveryHint)
        return null
    } catch (error) {
        const failure = `Settings not saved: ${reason(error)}`
        api.toast(failure, "error")
        return failure
    }
}

/** Offer to apply the saved models to the live loop (recover) or replace it (restart). */
export async function offerRecovery(api: ActionApi, port: SettingsPort, hint: string | null): Promise<void> {
    const apply = await api.confirm(
        "Loop recovery needed",
        `${hint ?? "The live Fleet loop does not use the configured model."}\n\nApply the configured models now?`,
        { yes: "Recover", no: "Later" },
    )
    if (!apply) return
    try {
        const reply = replyRecord<{ ok?: boolean; action?: string; error?: string; next_step?: string }>(
            await port.recover(),
        )
        if (!reply || reply.ok !== true) {
            api.toast(failureText("Loop recovery failed", reply), "error")
            return
        }
        if (reply.action === "noop") {
            const nextStep = typeof reply.next_step === "string" ? reply.next_step : ""
            api.toast(nextStep || "No loop recovery needed.", "info")
            return
        }
        if (reply.action === "no-live-session") {
            const nextStep = typeof reply.next_step === "string" ? reply.next_step : ""
            api.toast(nextStep || "No live Fleet loop.", "info")
            return
        }
        api.toast("Loop recovered", "success")
    } catch (error) {
        api.toast(`Loop recovery failed: ${reason(error)}`, "error")
    }
}

/** The settings menu: loop until the user leaves. */
export async function settingsMenu(api: ActionApi, port: SettingsPort): Promise<void> {
    let notice: string | null = null
    for (;;) {
        let state: SettingsState
        try {
            state = deriveSettingsState(await port.load())
        } catch (error) {
            api.toast(`Settings unavailable: ${reason(error)}`, "error")
            return
        }
        const lines = [...(notice ? [notice] : []), ...conflictLines(state)]
        const options: SelectOption<string>[] = [
            ...state.roles.map((role) => ({ value: `role:${role.role}`, title: roleLabel(role) })),
            ...(state.needsRecovery ? [{ value: "recover", title: "Model differs" }] : []),
            { value: "restart", title: "Restart Fleet loop" },
        ]
        const choice = await api.select(["Fleet settings", ...lines].join("\n"), options)
        if (!choice) return
        if (choice === "recover") {
            await offerRecovery(api, port, state.recoveryHint)
            continue
        }
        if (choice === "restart") {
            if (!(await api.confirm("Restart loop", "Replace the live Fleet loop with a fresh one?"))) continue
            try {
                const reply = replyRecord<LoopRestartReply>(await port.restart())
                if (!reply || reply.ok !== true) {
                    api.toast(failureText("Loop restart failed", reply), "error")
                    continue
                }
                const toast = loopRestartToast(reply)
                api.toast(toast.text, toast.variant === "default" ? "info" : toast.variant)
            } catch (error) {
                api.toast(`Loop restart failed: ${reason(error)}`, "error")
            }
            continue
        }
        const role = state.roles.find((item) => `role:${item.role}` === choice)
        if (!role) continue
        const field = role.supportsEffort
            ? await api.select("Change", [
                  { value: "model", title: "Model" },
                  { value: "effort", title: "Effort" },
              ])
            : "model"
        if (field === "model") {
            const model = await pickModel(api, state, role)
            if (model) notice = await saveSelection(api, port, { models: { [role.role]: model } })
        } else if (field === "effort") {
            const effort = await pickEffort(api, state, role)
            if (effort !== undefined) notice = await saveSelection(api, port, { efforts: { [role.role]: effort } })
        }
    }
}
