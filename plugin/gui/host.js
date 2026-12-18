/* eslint-disable @typescript-eslint/no-require-imports -- Psychoscript modules are zero-build CommonJS */
/* global module, require, setInterval */

const { renderBoard } = require("./view")

const PANEL_ID = "fleet"
const COMMAND_ID = "open"
const DIALOG_ID = "board"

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
            return Dialog.AlertAsync({ title: options.title, body: options.body })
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
            setInterval(callback, ms) {
                return setInterval(callback, ms)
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
            Layout.TogglePanel(PANEL_ID, { transition: "default" })
        },
        openSide(data) {
            Layout.OpenPanel(PANEL_ID, { sessionId: data.sessionId, transition: "default" })
        },
        openPopup(data) {
            Dialog.Open(DIALOG_ID, { sessionId: data.sessionId, directory: data.directory })
        },
        closePopup() {
            Dialog.Close()
        },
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
    }
}

module.exports = { COMMAND_ID, DIALOG_ID, PANEL_ID, createPsychoscriptHost, mapResponse }
