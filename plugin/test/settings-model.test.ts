// Test kinds: state-based unit (view-model derivation), collaboration (recording
// SettingsPort and ActionApi), and a source scan guardrail. Model names below are
// synthetic placeholders, never real identifiers.
import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import {
    conflictLines,
    createSettingsPort,
    deriveSettingsState,
    offerRecovery,
    roleLabel,
    settingsMenu,
    type SettingsPort,
    type SettingsSelection,
    type SettingsView,
} from "../src/settings-model.ts"
import {
    createPsychoscriptSettingsApi,
    loopRestartToast as psychoscriptLoopRestartToast,
    runPsychoscriptSettings,
    type PsychoscriptAlertDialog,
    type PsychoscriptConfirmDialog,
    type PsychoscriptPromptDialog,
    type PsychoscriptSelectDialog,
    type PsychoscriptSettingsPorts,
} from "../src/psychoscript-settings.ts"
import type { ActionApi, SelectOption } from "../src/ui-actions.ts"

const VIEW: SettingsView = {
    roles: [
        { role: "worker", model: "p/b-model", effort: null, source: "config" },
        { role: "primary", model: "p/a-model", effort: "high", source: "config", conflicts: [{ role: "primary" }] },
        { role: "scout", model: "p/b-model", source: "config" },
        { role: "architect", model: null, effort: null },
    ],
    conflicts: [{ role: "primary", model: "x/pin", source_path: "/user/opencode.jsonc" }],
    effort_levels: ["low", "high"],
    needs_recovery: false,
}

const MENU_TITLE =
    "Fleet settings\nGlobal override for primary (x/pin) in /user/opencode.jsonc is ignored; the fleet config wins."

type Script = { selects?: unknown[]; prompts?: Array<string | undefined>; confirms?: Array<boolean | undefined> }

function recordingApi(script: Script = {}) {
    const selects: Array<{ title: string; options: readonly SelectOption<unknown>[]; current?: unknown }> = []
    const prompts: Array<{
        title: string
        options?: { description?: string; placeholder?: string; value?: string }
    }> = []
    const toasts: Array<{ message: string; variant?: string }> = []
    const confirms: Array<{ title: string; message: string }> = []
    const calls: Array<{ method: string; params?: Record<string, unknown> }> = []
    let s = 0
    let p = 0
    let c = 0
    const api: ActionApi = {
        root: "/workspace",
        async call(method, params) {
            calls.push({ method, params })
            return { ok: true }
        },
        async alert() {},
        async confirm(title, message) {
            confirms.push({ title, message })
            return script.confirms?.[c++]
        },
        async prompt(title: string, options?: { description?: string; placeholder?: string; value?: string }) {
            prompts.push({ title, options })
            return script.prompts?.[p++]
        },
        async select<T>(title: string, options: readonly SelectOption<T>[], current?: T) {
            selects.push({ title, options, current })
            return script.selects?.[s++] as T | undefined
        },
        toast(message, variant) {
            toasts.push({ message, variant })
        },
    }
    return { api, selects, prompts, toasts, confirms, calls }
}

function recordingPort(
    options: {
        views?: SettingsView[]
        saveError?: unknown
        loadError?: unknown
        recoverReply?: unknown
        restartReply?: unknown
        recoverError?: unknown
        restartError?: unknown
    } = {},
) {
    const events: string[] = []
    const saves: SettingsSelection[] = []
    let loads = 0
    const port: SettingsPort = {
        async load() {
            events.push("load")
            if (options.loadError) throw options.loadError
            return options.views?.[Math.min(loads++, options.views.length - 1)] ?? VIEW
        },
        async save(selection) {
            events.push("save")
            saves.push(selection)
            if (options.saveError) throw options.saveError
            return options.views?.[options.views.length - 1] ?? VIEW
        },
        async recover() {
            events.push("recover")
            if (options.recoverError) throw options.recoverError
            return options.recoverReply
        },
        async restart() {
            events.push("restart")
            if (options.restartError) throw options.restartError
            return options.restartReply
        },
    }
    return { port, events, saves }
}

const RECOVERY_VIEW: SettingsView = { ...VIEW, needs_recovery: true, recovery_hint: "run recovery" }

test("deriveSettingsState lists unique sorted model options and effort support", () => {
    // Arrange
    const view: SettingsView = {
        ...VIEW,
        roles: [
            ...(VIEW.roles ?? []),
            { role: "secondary", model: "p/a-model", effort: "low", source: "config" },
            { role: "fallback", model: "p/b-model", source: "config" },
        ],
    }

    // Act
    const state = deriveSettingsState(view)

    // Assert
    assert.deepEqual(state.modelOptions, ["p/a-model", "p/b-model"])
    assert.deepEqual(
        state.roles.map((role) => [role.role, role.supportsEffort, role.conflicted]),
        [
            ["worker", false, false],
            ["primary", true, true],
            ["scout", false, false],
            ["architect", true, false],
            ["secondary", true, false],
            ["fallback", true, false],
        ],
    )
    assert.deepEqual(state.effortLevels, ["low", "high"])
    assert.equal(state.needsRecovery, false)
    assert.equal(state.recoveryHint, null)
})

test("deriveSettingsState tolerates an empty read model", () => {
    // Act
    const state = deriveSettingsState({})

    // Assert
    assert.deepEqual(state, {
        roles: [],
        conflicts: [],
        effortLevels: [],
        modelOptions: [],
        needsRecovery: false,
        recoveryHint: null,
    })
})

test("roleLabel shows model, effort and the global override flag", () => {
    // Arrange
    const [worker, primary, , architect] = deriveSettingsState(VIEW).roles

    // Act
    const labels = [roleLabel(worker), roleLabel(primary), roleLabel(architect)]

    // Assert
    assert.deepEqual(labels, [
        "worker: p/b-model",
        "primary: p/a-model · effort high · override",
        "architect: unset · effort default",
    ])
})

test("conflictLines names the role, model and source file, with fallbacks", () => {
    // Arrange
    const state = deriveSettingsState({ conflicts: [{ role: "worker", model: "x/pin", source_path: "/f.json" }, {}] })

    // Act
    const lines = conflictLines(state)

    // Assert
    assert.deepEqual(lines, [
        "Global override for worker (x/pin) in /f.json is ignored; the fleet config wins.",
        "Global override for a role (unknown model) in an unknown file is ignored; the fleet config wins.",
    ])
})

test("conflictLines reports an unreadable override file with its read error", () => {
    // Arrange
    const state = deriveSettingsState({
        conflicts: [{ source_path: "/user/opencode.jsonc", error: "permission denied" }, { error: "invalid JSON" }],
    })

    // Act
    const lines = conflictLines(state)

    // Assert
    assert.deepEqual(lines, [
        "Could not read /user/opencode.jsonc: permission denied",
        "Could not read an unknown file: invalid JSON",
    ])
})

test("createSettingsPort reads model selections", async () => {
    // Arrange
    const { api, calls } = recordingApi()
    const port = createSettingsPort(api)

    // Act
    await port.load()

    // Assert
    assert.deepEqual(calls, [{ method: "model_selections", params: undefined }])
})

test("createSettingsPort saves model selections once", async () => {
    // Arrange
    const { api, calls } = recordingApi()
    const port = createSettingsPort(api)

    // Act
    await port.save({ models: { worker: "p/a-model" } })

    // Assert
    assert.deepEqual(calls, [{ method: "set_model_selections", params: { models: { worker: "p/a-model" } } }])
})

test("createSettingsPort recovers the Fleet loop", async () => {
    // Arrange
    const { api, calls } = recordingApi()
    const port = createSettingsPort(api)

    // Act
    await port.recover()

    // Assert
    assert.deepEqual(calls, [{ method: "model_recover", params: undefined }])
})

test("createSettingsPort restarts the Fleet loop", async () => {
    // Arrange
    const { api, calls } = recordingApi()
    const port = createSettingsPort(api)

    // Act
    await port.restart()

    // Assert
    assert.deepEqual(calls, [{ method: "loop_restart", params: undefined }])
})

test("settingsMenu reports an unavailable read model and shows no menu", async () => {
    // Arrange
    const { api, selects, toasts } = recordingApi()
    const { port } = recordingPort({ loadError: new Error("engine down") })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.equal(selects.length, 0)
    assert.deepEqual(toasts, [{ message: "Settings unavailable: engine down", variant: "error" }])
})

test("settingsMenu lists every role and never writes when dismissed", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: [undefined] })
    const { port, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(events, ["load"])
    assert.match(selects[0].title, /Global override for primary \(x\/pin\) in \/user\/opencode\.jsonc/)
    assert.deepEqual(
        selects[0].options.map((option) => option.value),
        ["role:worker", "role:primary", "role:scout", "role:architect", "restart"],
    )
})

test("settingsMenu renders an unreadable override file as a read error, not an unknown model", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: [undefined] })
    const { port } = recordingPort({
        views: [
            {
                ...VIEW,
                conflicts: [{ source_path: "/user/opencode.jsonc", error: "permission denied" }],
            },
        ],
    })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.equal(selects[0].title, "Fleet settings\nCould not read /user/opencode.jsonc: permission denied")
})

test("saving a model for a role calls the engine operation exactly once", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["role:worker", "p/a-model", undefined] })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(saves, [{ models: { worker: "p/a-model" } }])
    assert.deepEqual(events, ["load", "save", "load"])
    assert.deepEqual(toasts, [{ message: "Settings saved", variant: "success" }])
})

test("a typed model reference is saved after the Other choice", async () => {
    // Arrange
    const { api } = recordingApi({
        selects: ["role:worker", "__other__", undefined],
        prompts: ["  p/typed  "],
    })
    const { port, saves } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(saves, [{ models: { worker: "p/typed" } }])
})

test("dismissing the model picker saves nothing", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: ["role:worker", undefined, undefined] })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(
        selects.map(({ title }) => title),
        [MENU_TITLE, "Model for worker", MENU_TITLE],
    )
    assert.deepEqual(events, ["load", "load"])
    assert.deepEqual(saves, [])
})

test("dismissing the Other model prompt saves nothing", async () => {
    // Arrange
    const { api, selects, prompts } = recordingApi({
        selects: ["role:worker", "__other__", undefined],
        prompts: [undefined],
    })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(
        selects.map(({ title }) => title),
        [MENU_TITLE, "Model for worker", MENU_TITLE],
    )
    assert.deepEqual(
        prompts.map(({ title }) => title),
        ["Model for worker"],
    )
    assert.deepEqual(events, ["load", "load"])
    assert.deepEqual(saves, [])
})

test("effort roles choose between model and effort, offer no Default option, and save the effort level", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: ["role:primary", "effort", "low", undefined] })
    const { port, saves } = recordingPort({ views: [VIEW, { ...VIEW, needs_recovery: false }] })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(saves, [{ efforts: { primary: "low" } }])
    assert.deepEqual(
        selects[2].options.map((option) => option.value),
        ["low", "high"],
    )
    assert.deepEqual(
        selects[2].options.map((option) => option.title),
        ["low", "high"],
    )
    assert.equal(selects[2].current, "high")
})

test("a role without an effort pin offers only effort levels and preselects nothing", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: ["role:architect", "effort", "low", undefined] })
    const { port, saves } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.equal(selects[2].current, undefined)
    assert.deepEqual(
        selects[2].options.map((option) => option.value),
        ["low", "high"],
    )
    assert.deepEqual(saves, [{ efforts: { architect: "low" } }])
})

test("dismissing the effort picker saves nothing", async () => {
    // Arrange
    const { api, selects, prompts } = recordingApi({
        selects: ["role:primary", "effort", undefined, undefined],
    })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(
        selects.map(({ title }) => title),
        [MENU_TITLE, "Change", "Effort for primary", MENU_TITLE],
    )
    assert.deepEqual(prompts, [])
    assert.deepEqual(events, ["load", "load"])
    assert.deepEqual(saves, [])
})

test("dismissing the Change picker saves nothing", async () => {
    // Arrange
    const { api, selects, prompts } = recordingApi({ selects: ["role:primary", undefined, undefined] })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(
        selects.map(({ title }) => title),
        [MENU_TITLE, "Change", MENU_TITLE],
    )
    assert.deepEqual(prompts, [])
    assert.deepEqual(events, ["load", "load"])
    assert.deepEqual(saves, [])
})

test("an unknown role input opens no editor and saves nothing", async () => {
    // Arrange
    const { api, selects, prompts } = recordingApi({ selects: ["role:unknown", undefined] })
    const { port, saves, events } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(
        selects.map(({ title }) => title),
        [MENU_TITLE, MENU_TITLE],
    )
    assert.deepEqual(prompts, [])
    assert.deepEqual(events, ["load", "load"])
    assert.deepEqual(saves, [])
})

test("a rejected save shows the engine reason, reloads, and does nothing else", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["role:worker", "p/a-model", undefined] })
    const { port, events } = recordingPort({ saveError: new Error("invalid model selection: worker unknown") })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(events, ["load", "save", "load"])
    assert.deepEqual(toasts, [
        { message: "Settings not saved: invalid model selection: worker unknown", variant: "error" },
    ])
})

test("a non-error rejection is shown as text", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["role:worker", "p/a-model", undefined] })
    const { port } = recordingPort({ saveError: "rejected" })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.equal(toasts[0].message, "Settings not saved: rejected")
})

test("a transport rejection object is shown by its message", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["role:worker", "p/a-model", undefined] })
    const { port } = recordingPort({ saveError: { message: "worker: model unknown" } })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.equal(toasts[0].message, "Settings not saved: worker: model unknown")
})

test("a save that leaves the loop stale offers recovery and applies it on confirm", async () => {
    // Arrange
    const { api, confirms, toasts } = recordingApi({
        selects: ["role:worker", "p/a-model", undefined],
        confirms: [true],
    })
    const { port, events } = recordingPort({
        views: [VIEW, RECOVERY_VIEW],
        recoverReply: {
            ok: true,
            action: "retargeted",
            next_step: "The live loop session now uses the configured model.",
        },
    })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(events, ["load", "save", "recover", "load"])
    assert.match(confirms[0].message, /run recovery/)
    assert.deepEqual(
        toasts.map((toast) => toast.message),
        ["Settings saved", "Loop recovered"],
    )
})

test("declining recovery leaves the loop untouched", async () => {
    // Arrange
    const { api } = recordingApi({ confirms: [false] })
    const { port, events } = recordingPort()

    // Act
    await offerRecovery(api, port, null)

    // Assert
    assert.deepEqual(events, [])
})

test("a recovery failure thrown by the port reports the reason", async () => {
    // Arrange
    const { api, toasts, confirms } = recordingApi({ confirms: [true] })
    const { port } = recordingPort({ recoverError: new Error("busy") })

    // Act
    await offerRecovery(api, port, null)

    // Assert
    assert.deepEqual(toasts, [{ message: "Loop recovery failed: busy", variant: "error" }])
    assert.match(confirms[0].message, /does not use the configured model/)
})

const RECOVERY_REPLIES: Array<{ name: string; reply: unknown; text: string; variant: string }> = [
    { name: "a missing reply", reply: undefined, text: "Loop recovery failed: unknown error.", variant: "error" },
    { name: "a null reply", reply: null, text: "Loop recovery failed: unknown error.", variant: "error" },
    {
        name: "ok false with error and next step",
        reply: { ok: false, action: "busy", error: "busy now", next_step: "retry later." },
        text: "Loop recovery failed: busy now. retry later.",
        variant: "error",
    },
    {
        name: "ok false without error falls back to action",
        reply: { ok: false, action: "busy", next_step: "retry later." },
        text: "Loop recovery failed: busy. retry later.",
        variant: "error",
    },
    {
        name: "ok false with an empty error and no action",
        reply: { ok: false, error: "", next_step: "retry later." },
        text: "Loop recovery failed: unknown error. retry later.",
        variant: "error",
    },
    {
        name: "ok false without error, action, or next step",
        reply: { ok: false },
        text: "Loop recovery failed: unknown error.",
        variant: "error",
    },
    {
        name: "a reply without ok",
        reply: { action: "retargeted" },
        text: "Loop recovery failed: retargeted.",
        variant: "error",
    },
    {
        name: "ok true retargeted",
        reply: { ok: true, action: "retargeted", next_step: "done" },
        text: "Loop recovered",
        variant: "success",
    },
    {
        name: "ok true noop shows the engine guidance",
        reply: {
            ok: true,
            action: "noop",
            next_step: "The loop session already uses the configured model; no recovery is needed.",
        },
        text: "The loop session already uses the configured model; no recovery is needed.",
        variant: "info",
    },
    {
        name: "ok true noop without next step",
        reply: { ok: true, action: "noop" },
        text: "No loop recovery needed.",
        variant: "info",
    },
    {
        name: "ok false takes precedence over noop guidance",
        reply: { ok: false, action: "noop", error: "not applied", next_step: "retry later." },
        text: "Loop recovery failed: not applied. retry later.",
        variant: "error",
    },
    {
        name: "ok true no live session shows next step",
        reply: { ok: true, action: "no-live-session", next_step: "Run fleet_tick to start one." },
        text: "Run fleet_tick to start one.",
        variant: "info",
    },
    {
        name: "ok true no live session without next step",
        reply: { ok: true, action: "no-live-session" },
        text: "No live Fleet loop.",
        variant: "info",
    },
]

for (const scenario of RECOVERY_REPLIES) {
    test(`recovery reply handling: ${scenario.name}`, async () => {
        // Arrange
        const { api, toasts } = recordingApi({ confirms: [true] })
        const { port } = recordingPort({ recoverReply: scenario.reply })

        // Act
        await offerRecovery(api, port, null)

        // Assert
        assert.deepEqual(toasts, [{ message: scenario.text, variant: scenario.variant }])
    })
}

const RESTART_REPLIES: Array<{ name: string; reply: unknown; text: string; variant: string }> = [
    { name: "a missing reply", reply: undefined, text: "Loop restart failed: unknown error.", variant: "error" },
    { name: "a null reply", reply: null, text: "Loop restart failed: unknown error.", variant: "error" },
    {
        name: "ok false with error and next step",
        reply: { ok: false, action: "busy", error: "busy now", next_step: "run fleet_loop_restart." },
        text: "Loop restart failed: busy now. run fleet_loop_restart.",
        variant: "error",
    },
    {
        name: "ok false without error falls back to action",
        reply: { ok: false, action: "failed", next_step: "retry." },
        text: "Loop restart failed: failed. retry.",
        variant: "error",
    },
    {
        name: "ok false without error or action",
        reply: { ok: false },
        text: "Loop restart failed: unknown error.",
        variant: "error",
    },
    {
        name: "a reply without ok",
        reply: { action: "restarted", session: "ses_loop" },
        text: "Loop restart failed: restarted.",
        variant: "error",
    },
    {
        name: "ok true restarted",
        reply: { ok: true, action: "restarted", session: "ses_loop", next_step: "ready" },
        text: "Loop restarted. New session ses_loop.",
        variant: "success",
    },
    {
        name: "ok true restarted with retirement failure",
        reply: { ok: true, action: "restarted", retirement_failed: true, next_step: "retire it." },
        text: "Loop restarted. New session unknown. The old session could not be retired. retire it.",
        variant: "info",
    },
    {
        name: "ok true already replaced",
        reply: { ok: true, action: "already_replaced", session: "ses_loop", next_step: "ready" },
        text: "Loop already replaced. Live session ses_loop.",
        variant: "info",
    },
    {
        name: "ok true busy",
        reply: { ok: true, action: "busy", next_step: "retry later." },
        text: "Another loop operation is running. retry later.",
        variant: "info",
    },
    {
        name: "ok true no session",
        reply: { ok: true, action: "no_session", next_step: "run fleet_tick." },
        text: "No live loop session. run fleet_tick.",
        variant: "info",
    },
    {
        name: "ok true with an unknown action",
        reply: { ok: true, action: "mystery", next_step: "look around." },
        text: "Loop restart failed: mystery. look around.",
        variant: "error",
    },
]

for (const scenario of RESTART_REPLIES) {
    test(`restart reply handling: ${scenario.name}`, async () => {
        // Arrange
        const { api, toasts } = recordingApi({ selects: ["restart", undefined], confirms: [true] })
        const { port, events } = recordingPort({ restartReply: scenario.reply })

        // Act
        await settingsMenu(api, port)

        // Assert
        assert.deepEqual(events, ["load", "restart", "load"])
        assert.deepEqual(toasts, [{ message: scenario.text, variant: scenario.variant }])
    })
}

test("the recover entry appears only when recovery is needed and offers it", async () => {
    // Arrange
    const { api, selects, confirms } = recordingApi({ selects: ["recover", undefined], confirms: [true] })
    const { port, events } = recordingPort({
        views: [RECOVERY_VIEW],
        recoverReply: { ok: true, action: "retargeted", next_step: "done" },
    })

    // Act
    await settingsMenu(api, port)

    // Assert
    const recover = selects[0].options.find((option) => option.value === "recover")
    assert.equal(
        selects[0].title,
        "Fleet settings\nGlobal override for primary (x/pin) in /user/opencode.jsonc is ignored; the fleet config wins.",
    )
    assert.equal(recover?.title, "Model differs")
    assert.equal(recover?.description, undefined)
    assert.equal(confirms[0]?.message, "run recovery\n\nApply the configured models now?")
    assert.deepEqual(events, ["load", "recover", "load"])
})

test("restart replaces the loop only after confirmation", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["restart", "restart", undefined], confirms: [false, true] })
    const { port, events } = recordingPort({
        restartReply: { ok: true, action: "restarted", session: "ses_loop", next_step: "ready" },
    })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(events, ["load", "load", "restart", "load"])
    assert.deepEqual(toasts, [{ message: "Loop restarted. New session ses_loop.", variant: "success" }])
})

test("a restart failure thrown by the port reports the reason", async () => {
    // Arrange
    const { api, toasts } = recordingApi({ selects: ["restart", undefined], confirms: [true] })
    const { port } = recordingPort({ restartError: new Error("busy") })

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(toasts, [{ message: "Loop restart failed: busy", variant: "error" }])
})

test("guardrail: the settings UI never references config file writes", () => {
    // Arrange
    const sources = [
        new URL("../src/settings-model.ts", import.meta.url),
        new URL("../src/ui-actions.ts", import.meta.url),
        new URL("../src/tui-controller.ts", import.meta.url),
        new URL("../gui/board-controller.js", import.meta.url),
        new URL("../gui/bridge.js", import.meta.url),
    ].map((url) => readFileSync(url, "utf8"))

    // Act
    const offending = sources.flatMap(
        (source) => source.match(/config\.json|writeFile|node:fs|appendFile|renameSync/g) ?? [],
    )

    // Assert
    assert.deepEqual(offending, [])
})

test("a role without a model offers an empty typed value and no current model", async () => {
    // Arrange
    const { api, selects } = recordingApi({
        selects: ["role:architect", "model", "__other__", undefined],
        prompts: ["p/typed"],
    })
    const { port, saves } = recordingPort()

    // Act
    await settingsMenu(api, port)

    // Assert
    assert.deepEqual(saves, [{ models: { architect: "p/typed" } }])
    assert.equal(selects[2].current, undefined)
})

test("recovery without a hint lists the entry without a description", async () => {
    // Arrange
    const { api, selects } = recordingApi({ selects: [undefined] })
    const { port } = recordingPort({ views: [{ ...VIEW, needs_recovery: true }] })

    // Act
    await settingsMenu(api, port)

    // Assert
    const recover = selects[0].options.find((option) => option.value === "recover")
    assert.equal(recover?.description, undefined)
})

type PsychoscriptDialogHandler = {
    query?: (root: string, method: string, params?: Record<string, unknown>) => unknown
    command?: (root: string, method: string, params?: Record<string, unknown>) => unknown
    select?: (dialog: PsychoscriptSelectDialog) => string | null | undefined
    prompt?: (dialog: PsychoscriptPromptDialog) => string | null | undefined
    confirm?: (dialog: PsychoscriptConfirmDialog) => boolean
    alert?: (dialog: PsychoscriptAlertDialog) => void
}

function recordingPsychoscriptPorts(handlers: PsychoscriptDialogHandler = {}) {
    const calls = {
        query: [] as Array<{ root: string; method: string; params?: Record<string, unknown> }>,
        command: [] as Array<{ root: string; method: string; params?: Record<string, unknown> }>,
        selects: [] as PsychoscriptSelectDialog[],
        prompts: [] as PsychoscriptPromptDialog[],
        confirms: [] as PsychoscriptConfirmDialog[],
        alerts: [] as PsychoscriptAlertDialog[],
        notify: [] as Array<{ text: string; variant?: string }>,
    }
    const ports: PsychoscriptSettingsPorts = {
        root: "/workspace",
        bridge: {
            query: {
                call(root, method, params) {
                    calls.query.push({ root, method, params })
                    return handlers.query ? handlers.query(root, method, params) : { result: {} }
                },
            },
            command: {
                call(root, method, params) {
                    calls.command.push({ root, method, params })
                    return handlers.command ? handlers.command(root, method, params) : { result: {} }
                },
            },
        },
        dialogs: {
            select(dialog) {
                calls.selects.push(dialog)
                return handlers.select ? handlers.select(dialog) : null
            },
            prompt(dialog) {
                calls.prompts.push(dialog)
                return handlers.prompt ? handlers.prompt(dialog) : null
            },
            confirm(dialog) {
                calls.confirms.push(dialog)
                return handlers.confirm ? handlers.confirm(dialog) : false
            },
            alert(dialog) {
                calls.alerts.push(dialog)
                if (handlers.alert) handlers.alert(dialog)
            },
        },
        notify(text, variant) {
            calls.notify.push({ text, variant })
        },
    }
    return { ports, calls }
}

test("the Desktop Settings adapter reads model selections through the query lane", async () => {
    // Arrange
    const view: SettingsView = { roles: [{ role: "worker", model: "p/a-model" }], effort_levels: ["low"] }
    const { ports, calls } = recordingPsychoscriptPorts({ query: () => ({ result: view }) })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("model_selections")

    // Assert
    assert.deepEqual(calls.query, [{ root: "/workspace", method: "model_selections", params: {} }])
    assert.equal(calls.command.length, 0)
    assert.deepEqual(result, view)
})

test("the Desktop Settings adapter maps a null load envelope to an empty view", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ query: () => null })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("model_selections")

    // Assert
    assert.deepEqual(calls.query, [{ root: "/workspace", method: "model_selections", params: {} }])
    assert.deepEqual(result, {})
})

test("the Desktop Settings adapter saves selections through the command lane", async () => {
    // Arrange
    const saved: SettingsView = { roles: [{ role: "worker", model: "p/b-model" }] }
    const selection = { models: { worker: "p/b-model" } }
    const { ports, calls } = recordingPsychoscriptPorts({ command: () => ({ result: saved }) })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("set_model_selections", selection)

    // Assert
    assert.deepEqual(calls.command, [{ root: "/workspace", method: "set_model_selections", params: selection }])
    assert.equal(calls.query.length, 0)
    assert.deepEqual(result, saved)
})

test("the Desktop Settings adapter maps a malformed save envelope to an empty view", async () => {
    // Arrange
    const selection = { efforts: { primary: "low" } }
    const { ports, calls } = recordingPsychoscriptPorts({ command: () => "malformed" })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("set_model_selections", selection)

    // Assert
    assert.deepEqual(calls.command, [{ root: "/workspace", method: "set_model_selections", params: selection }])
    assert.deepEqual(result, {})
})

test("the Desktop Settings adapter recovers the loop through the command lane", async () => {
    // Arrange
    const reply = { ok: true, action: "noop", next_step: "Already configured." }
    const { ports, calls } = recordingPsychoscriptPorts({ command: () => ({ result: reply }) })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("model_recover")

    // Assert
    assert.deepEqual(calls.command, [{ root: "/workspace", method: "model_recover", params: {} }])
    assert.equal(calls.query.length, 0)
    assert.deepEqual(result, reply)
})

test("the Desktop Settings adapter restarts the loop through the command lane", async () => {
    // Arrange
    const reply = { ok: true, action: "restarted", session: "ses_loop" }
    const { ports, calls } = recordingPsychoscriptPorts({ command: () => ({ result: reply }) })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.call("loop_restart")

    // Assert
    assert.deepEqual(calls.command, [{ root: "/workspace", method: "loop_restart", params: {} }])
    assert.equal(calls.query.length, 0)
    assert.deepEqual(result, reply)
})

test("the Desktop Settings adapter rejects unsupported methods without calling either bridge lane", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts()
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const error = await api.call("loop_tick").then(
        () => undefined,
        (reason: unknown) => reason,
    )

    // Assert
    assert.ok(error instanceof Error)
    assert.equal(error.message, "Unsupported Settings method: loop_tick")
    assert.deepEqual(calls.query, [])
    assert.deepEqual(calls.command, [])
})

test("the Desktop Settings adapter shows alerts through the dialog port", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts()
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    await api.alert("Attachment", "Details")

    // Assert
    assert.deepEqual(calls.alerts, [{ title: "Attachment", body: "Details" }])
})

test("the Desktop Settings adapter maps a confirmed action label", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ confirm: () => true })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.confirm("Loop recovery needed", "Apply?", { yes: "Recover", no: "Later" })

    // Assert
    assert.equal(result, true)
    assert.deepEqual(calls.confirms, [{ title: "Loop recovery needed", body: "Apply?", confirmLabel: "Recover" }])
})

test("the Desktop Settings adapter maps a confirmation without a custom action label", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ confirm: () => false })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.confirm("Restart loop", "Replace the live Fleet loop with a fresh one?")

    // Assert
    assert.equal(result, false)
    assert.deepEqual(calls.confirms, [{ title: "Restart loop", body: "Replace the live Fleet loop with a fresh one?" }])
    assert.equal(Object.hasOwn(calls.confirms[0] as object, "confirmLabel"), false)
})

test("the Desktop Settings adapter maps prompt defaults and a typed answer", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ prompt: () => "  p/c-model  " })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.prompt("Model for primary", {
        placeholder: "provider/model",
        value: "p/a-model",
    })

    // Assert
    assert.equal(result, "  p/c-model  ")
    assert.deepEqual(calls.prompts, [
        { title: "Model for primary", initial: "p/a-model", placeholder: "provider/model" },
    ])
})

test("the Desktop Settings adapter maps a prompt without options and reports cancellation", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ prompt: () => null })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.prompt("Model for scout")

    // Assert
    assert.equal(result, undefined)
    assert.deepEqual(calls.prompts, [{ title: "Model for scout", initial: "" }])
    assert.equal(Object.hasOwn(calls.prompts[0] as object, "placeholder"), false)
})

test("the Desktop Settings adapter maps select labels, descriptions, and the current value", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ select: () => "p/a-model" })
    const api = createPsychoscriptSettingsApi(ports)
    const options: SelectOption<string>[] = [
        { value: "p/a-model", title: "p/a-model" },
        { value: "__other__", title: "Other model…", description: "Type a provider/model reference" },
    ]

    // Act
    const result = await api.select("Model for primary", options, "p/a-model")

    // Assert
    assert.equal(result, "p/a-model")
    assert.deepEqual(calls.selects, [
        {
            title: "Model for primary",
            options: [
                { value: "p/a-model", label: "p/a-model" },
                { value: "__other__", label: "Other model…", description: "Type a provider/model reference" },
            ],
            value: "p/a-model",
        },
    ])
})

test("the Desktop Settings adapter maps a select without a current value and reports cancellation", async () => {
    // Arrange
    const { ports, calls } = recordingPsychoscriptPorts({ select: () => null })
    const api = createPsychoscriptSettingsApi(ports)

    // Act
    const result = await api.select("Fleet settings", [{ value: "restart", title: "Restart Fleet loop" }])

    // Assert
    assert.equal(result, undefined)
    assert.deepEqual(calls.selects, [
        { title: "Fleet settings", options: [{ value: "restart", label: "Restart Fleet loop" }] },
    ])
    assert.equal(Object.hasOwn(calls.selects[0] as object, "value"), false)
})

const PSYCHOSCRIPT_TOAST_VARIANTS = [
    { name: "success", variant: "success" as const, expected: "success" },
    { name: "error", variant: "error" as const, expected: "error" },
    { name: "info", variant: "info" as const, expected: "default" },
    { name: "warning", variant: "warning" as const, expected: "default" },
    { name: "missing", variant: undefined, expected: "default" },
] as const

for (const scenario of PSYCHOSCRIPT_TOAST_VARIANTS) {
    test(`the Desktop Settings adapter maps the ${scenario.name} toast variant`, () => {
        // Arrange
        const { ports, calls } = recordingPsychoscriptPorts()
        const api = createPsychoscriptSettingsApi(ports)

        // Act
        api.toast("Done", scenario.variant)

        // Assert
        assert.deepEqual(calls.notify, [{ text: "Done", variant: scenario.expected }])
    })
}

test("runPsychoscriptSettings drives the shared menu through the Desktop host adapter", async () => {
    // Arrange
    const view: SettingsView = {
        roles: [{ role: "worker", model: "p/a-model" }],
        effort_levels: ["low"],
    }
    const { ports, calls } = recordingPsychoscriptPorts({
        query: () => ({ result: view }),
        select: () => null,
    })

    // Act
    await runPsychoscriptSettings(ports)

    // Assert
    assert.deepEqual(calls.query, [{ root: "/workspace", method: "model_selections", params: {} }])
    assert.deepEqual(
        calls.selects.map((select) => select.title),
        ["Fleet settings"],
    )
    assert.equal(calls.command.length, 0)
})

test("the Desktop Settings host maps a restart reply through the shared toast mapper", () => {
    // Arrange
    const reply = { ok: true, action: "restarted", session: "S-loop" }

    // Act
    const toast = psychoscriptLoopRestartToast(reply)

    // Assert
    assert.deepEqual(toast, { text: "Loop restarted. New session S-loop.", variant: "success" })
})

test("the Desktop Settings host maps a missing restart reply to an unknown failure", () => {
    // Arrange
    const reply = undefined

    // Act
    const toast = psychoscriptLoopRestartToast(reply)

    // Assert
    assert.deepEqual(toast, { text: "Loop restart failed: unknown error.", variant: "error" })
})
