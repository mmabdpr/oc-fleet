/* eslint-disable @typescript-eslint/no-require-imports -- Psychoscript modules are zero-build CommonJS */
/* global module, require */

const { renderBoard, renderTaskDetail, renderTextDialog } = require("./view")

const PANEL_ID = "fleet"
const COMMAND_ID = "open"
const DIALOG_ID = "board"
const TASK_DIALOG_ID = "task"
const TEXT_DIALOG_ID = "text"

// Host alerts cannot scroll their body, so text longer than this is shown in
// the plugin-owned text page instead.
const LONG_TEXT_LINES = 6
const LONG_TEXT_CHARS = 400

function isLongText(body) {
    if (typeof body !== "string") return false
    return body.length > LONG_TEXT_CHARS || body.split("\n").length > LONG_TEXT_LINES
}

function mapResponse(response) {
    return {
        ok: response.ok,
        status: response.status,
        json: response.json ?? null,
        text: response.text,
        error: response.error ?? "",
    }
}

function createPsychoscriptHost(ctx, ui, task) {
    const Server = ctx.GetService("Server")
    const Layout = ctx.GetService("Layout")
    const Sessions = ctx.GetService("Sessions")
    const Tabs = ctx.GetService("Tabs")
    const Dialog = ctx.GetService("Dialog")
    const Toast = ctx.GetService("Toast")
    const changed = ctx.CreateSignal()
    const activeTimers = new Set()
    let panelShown = false
    ctx.Disposing.Connect(() => {
        for (const timer of [...activeTimers]) timer.clear()
    })

    // The plugin-owned dialog that is open (board popup or task detail), so a text
    // page that replaces it can restore it when the page closes.
    let current = null
    let pendingText = null

    function openDialog(id, data) {
        current = { id, data }
        Dialog.Open(id, data)
    }

    function closeDialog() {
        current = null
        Dialog.Close()
    }

    // The host already dismissed the plugin-owned dialog, so there is nothing
    // left to restore after a text page closes.
    function dialogDismissed() {
        current = null
    }

    function restore(pending) {
        if (pending.previous) {
            current = pending.previous
            Dialog.Open(pending.previous.id, pending.previous.data)
        } else {
            current = null
            Dialog.Close()
        }
    }

    const textDialog = {
        // The page closed from its Close action: restore what it replaced.
        close() {
            const pending = pendingText
            if (!pending) return
            pendingText = null
            restore(pending)
            pending.resolve()
        },
        // The host already closed the page (Escape or backdrop): only restore.
        dismiss() {
            const pending = pendingText
            if (!pending) return
            pendingText = null
            if (pending.previous) {
                current = pending.previous
                Dialog.Open(pending.previous.id, pending.previous.data)
            } else {
                current = null
            }
            pending.resolve()
        },
    }

    const dialogs = {
        prompt(options) {
            return Dialog.PromptAsync({
                title: options.title,
                placeholder: options.placeholder,
                initial: options.initial,
            })
        },
        select(options) {
            return Dialog.SelectAsync({
                title: options.title,
                options: options.options,
                value: options.value,
            })
        },
        confirm(options) {
            return Dialog.ConfirmAsync({
                title: options.title,
                body: options.body,
                confirmLabel: options.confirmLabel,
                destructive: options.destructive,
            })
        },
        alert(options) {
            if (!isLongText(options.body)) return Dialog.AlertAsync({ title: options.title, body: options.body })
            return new Promise((resolve) => {
                const replaced = pendingText
                pendingText = null
                if (replaced) replaced.resolve()
                pendingText = { resolve, previous: replaced ? replaced.previous : current }
                Dialog.Open(TEXT_DIALOG_ID, { title: options.title, body: options.body })
            })
        },
    }

    return {
        transport: {
            send(request) {
                return Server.RpcAsync(request.rpcId, request.method, request.input, {
                    directory: request.directory,
                }).then(mapResponse)
            },
        },
        dialogs,
        signal: {
            fire() {
                changed.Fire()
            },
            version() {
                return changed.Version()
            },
        },
        spawn(callback) {
            task.spawn(callback)
        },
        timers: {
            every(callback, ms) {
                let active = true
                let handle = null
                const clear = () => {
                    active = false
                    activeTimers.delete(timer)
                    if (handle !== null) {
                        const pending = handle
                        handle = null
                        task.cancel(pending)
                    }
                }
                const schedule = () => {
                    handle = task.delay(ms / 1000, () => {
                        handle = null
                        callback()
                        if (active) schedule()
                    })
                }
                const timer = { clear }
                activeTimers.add(timer)
                schedule()
                return timer
            },
            once(callback, ms) {
                let handle = null
                const timer = {
                    clear() {
                        activeTimers.delete(timer)
                        if (handle !== null) {
                            const pending = handle
                            handle = null
                            task.cancel(pending)
                        }
                    },
                }
                activeTimers.add(timer)
                handle = task.delay(ms / 1000, () => {
                    handle = null
                    activeTimers.delete(timer)
                    callback()
                })
                return timer
            },
        },
        notify(text, variant) {
            Toast.Show({ title: text, variant })
        },
        routedSession() {
            const routed = Sessions.Routed()
            return routed && routed.directory ? { id: routed.id, directory: routed.directory } : null
        },
        togglePanel() {
            panelShown = !panelShown
            Layout.TogglePanel(PANEL_ID, { transition: "default" })
        },
        openSide(data) {
            panelShown = true
            Layout.OpenPanel(PANEL_ID, { sessionId: data.sessionId, transition: "default" })
        },
        // Query: whether the side panel is the surface the user last saw. The
        // host exposes no panel-visibility read, so it is tracked from the
        // panel being opened, toggled, or rendered, and cleared when the board
        // popup takes over.
        panelOpen() {
            return panelShown
        },
        panelShown() {
            panelShown = true
        },
        openPopup(data) {
            panelShown = false
            openDialog(DIALOG_ID, { sessionId: data.sessionId, directory: data.directory })
        },
        closePopup() {
            closeDialog()
        },
        dialogDismissed,
        taskDialog: {
            open(data) {
                openDialog(TASK_DIALOG_ID, { sessionId: data.sessionId, directory: data.directory })
            },
            close() {
                closeDialog()
            },
        },
        textDialog,
        availability(sessionId) {
            const tabs = Tabs.List()
            const hasShellTab = Boolean(sessionId) && tabs.some((tab) => tab.sessionId === sessionId)
            return { narrow: Layout.Narrow(), hasShellTab }
        },
        openSession(sessionId) {
            Tabs.Open({ sessionId, focus: true })
        },
        onRoutedChanged(listener) {
            Sessions.RoutedChanged.Connect(listener)
        },
        addPanel(spec) {
            return ctx.AddPanel(spec)
        },
        addCommand(spec) {
            return ctx.AddCommand(spec)
        },
        addDialog(spec) {
            return ctx.AddDialog(spec)
        },
        renderBoard(view, model, handlers) {
            return renderBoard(ui, view, model, handlers)
        },
        renderTaskDetail(view, model, handlers) {
            return renderTaskDetail(ui, view, model, handlers)
        },
        renderTextDialog(view, data, handlers) {
            return renderTextDialog(ui, view, data, handlers)
        },
    }
}

module.exports = {
    COMMAND_ID,
    DIALOG_ID,
    TASK_DIALOG_ID,
    TEXT_DIALOG_ID,
    PANEL_ID,
    createPsychoscriptHost,
    mapResponse,
}
