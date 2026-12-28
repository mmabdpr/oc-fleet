/* global module, exports */
// Generated from plugin/src/psychoscript-settings.ts by plugin/scripts/generate-psychoscript-settings.ts.
// Do not edit by hand; run `npm run generate:gui` in plugin/ to refresh.

"use strict"
Object.defineProperty(exports, Symbol.toStringTag, { value: "Module" })
function loopRestartToast$1(reply) {
    const next = reply.next_step ? ` ${reply.next_step}` : ""
    switch (reply.action) {
        case "restarted": {
            const text = `Loop restarted. New session ${reply.session ?? "unknown"}.`
            return reply.retirement_failed
                ? { text: `${text} The old session could not be retired.${next}`, variant: "default" }
                : { text, variant: "success" }
        }
        case "already_replaced":
            return { text: `Loop already replaced. Live session ${reply.session ?? "unknown"}.`, variant: "default" }
        case "busy":
            return { text: `Another loop operation is running.${next}`, variant: "default" }
        case "no_session":
            return { text: `No live loop session.${next}`, variant: "default" }
        default:
            return {
                text: `Loop restart failed: ${reply.error ?? reply.action ?? "unknown error"}.${next}`,
                variant: "error",
            }
    }
}
const EFFORT_ROLES = ["primary", "secondary", "fallback", "architect"]
const OTHER_MODEL = "__other__"
function createSettingsPort(api) {
    return {
        load: async () => await api.call("model_selections"),
        save: async (selection) => await api.call("set_model_selections", { ...selection }),
        recover: () => api.call("model_recover"),
        restart: () => api.call("loop_restart"),
    }
}
function deriveSettingsState(view) {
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
function roleLabel(role) {
    const effort = role.supportsEffort ? ` · effort ${role.effort ?? "default"}` : ""
    return `${role.role}: ${role.model ?? "unset"}${effort}${role.conflicted ? " · override" : ""}`
}
function conflictLines(state) {
    return state.conflicts.map((conflict) => {
        const file = conflict.source_path ?? "an unknown file"
        if (typeof conflict.error === "string") return `Could not read ${file}: ${conflict.error}`
        return `Global override for ${conflict.role ?? "a role"} (${conflict.model ?? "unknown model"}) in ${file} is ignored; the fleet config wins.`
    })
}
function reason(error) {
    if (error instanceof Error) return error.message
    if (typeof error === "object" && error !== null && "message" in error) return String(error.message)
    return String(error)
}
async function pickModel(api, state, role) {
    const options = [
        ...state.modelOptions.map((value) => ({ value, title: value })),
        { value: OTHER_MODEL, title: "Other model…", description: "Type a provider/model reference" },
    ]
    const choice = await api.select(`Model for ${role.role}`, options, role.model ?? void 0)
    if (choice !== OTHER_MODEL) return choice
    return (
        await api.prompt(`Model for ${role.role}`, { placeholder: "provider/model", value: role.model ?? "" })
    )?.trim()
}
async function pickEffort(api, state, role) {
    return api.select(
        `Effort for ${role.role}`,
        state.effortLevels.map((value) => ({ value, title: value })),
        role.effort ?? void 0,
    )
}
function replyRecord(value) {
    return typeof value === "object" && value !== null ? value : void 0
}
function failureText(label, reply) {
    const record = reply ?? {}
    const error = typeof record.error === "string" ? record.error : ""
    const action = typeof record.action === "string" ? record.action : ""
    const detail = error || action || "unknown error"
    const nextStep = typeof record.next_step === "string" ? record.next_step : ""
    const next = nextStep ? ` ${nextStep}` : ""
    return `${label}: ${detail}.${next}`
}
async function saveSelection(api, port, selection) {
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
async function offerRecovery(api, port, hint) {
    const apply = await api.confirm(
        "Loop recovery needed",
        `${hint ?? "The live Fleet loop does not use the configured model."}

Apply the configured models now?`,
        { yes: "Recover", no: "Later" },
    )
    if (!apply) return
    try {
        const reply = replyRecord(await port.recover())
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
async function settingsMenu(api, port) {
    let notice = null
    for (;;) {
        let state
        try {
            state = deriveSettingsState(await port.load())
        } catch (error) {
            api.toast(`Settings unavailable: ${reason(error)}`, "error")
            return
        }
        const lines = [...(notice ? [notice] : []), ...conflictLines(state)]
        const options = [
            ...state.roles.map((role2) => ({ value: `role:${role2.role}`, title: roleLabel(role2) })),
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
                const reply = replyRecord(await port.restart())
                if (!reply || reply.ok !== true) {
                    api.toast(failureText("Loop restart failed", reply), "error")
                    continue
                }
                const toast = loopRestartToast$1(reply)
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
            if (effort !== void 0) notice = await saveSelection(api, port, { efforts: { [role.role]: effort } })
        }
    }
}
function resultOf(response) {
    if (typeof response !== "object" || response === null) return void 0
    return response.result
}
async function callLane(lane, root, method, params) {
    return resultOf(await lane.call(root, method, params ?? {}))
}
function createPsychoscriptSettingsApi(ports) {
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
            const dialog = { title, body: message }
            if (options?.yes !== void 0) dialog.confirmLabel = options.yes
            return await ports.dialogs.confirm(dialog)
        },
        async prompt(title, options) {
            const dialog = { title, initial: options?.value ?? "" }
            if (options?.placeholder !== void 0) dialog.placeholder = options.placeholder
            const answer = await ports.dialogs.prompt(dialog)
            return typeof answer === "string" ? answer : void 0
        },
        async select(title, options, current) {
            const mapped = options.map((option) => {
                const entry = { value: String(option.value), label: option.title }
                if (option.description !== void 0) entry.description = option.description
                return entry
            })
            const dialog = { title, options: mapped }
            if (current !== void 0) dialog.value = String(current)
            const choice = await ports.dialogs.select(dialog)
            return typeof choice === "string" ? choice : void 0
        },
        toast(message, variant) {
            ports.notify(message, variant === "success" || variant === "error" ? variant : "default")
        },
    }
}
function runPsychoscriptSettings(ports) {
    const api = createPsychoscriptSettingsApi(ports)
    return settingsMenu(api, createSettingsPort(api))
}
function loopRestartToast(reply) {
    return loopRestartToast$1(reply ?? {})
}
exports.createPsychoscriptSettingsApi = createPsychoscriptSettingsApi
exports.loopRestartToast = loopRestartToast
exports.runPsychoscriptSettings = runPsychoscriptSettings
exports.settingsMenu = settingsMenu
module.exports = exports
