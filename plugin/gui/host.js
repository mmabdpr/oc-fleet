/* global module */

const PANEL_ID = "fleet"
const COMMAND_ID = "open"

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
    const changed = ctx.CreateSignal()

    return {
        transport: {
            send(request) {
                return Server.RpcAsync(request.rpcId, request.method, request.input, {
                    directory: request.directory,
                }).then(mapResponse)
            },
        },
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
        togglePanel() {
            Layout.TogglePanel(PANEL_ID, { transition: "default" })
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
        renderPanel(view, model, handlers) {
            return view.Memo("fleet-panel", model.version, () => {
                const lines = model.lines.map((line) =>
                    ui.text(line.text, { key: line.key, size: 12, color: line.color }),
                )
                return ui.col({ key: "fleet-panel", w: "full", h: "full", pad: 16, gap: 12 }, [
                    ...lines,
                    ui.row({ key: "fleet-actions", w: "full", gap: 8 }, [
                        ui.button({
                            key: "fleet-refresh",
                            text: "Refresh",
                            variant: "neutral",
                            size: "small",
                            disabled: model.busy,
                            onPress: view.Handler(handlers.refresh),
                        }),
                        ui.button({
                            key: "fleet-tick",
                            text: "Run tick",
                            variant: "neutral",
                            size: "small",
                            disabled: !model.canAct,
                            onPress: view.Handler(handlers.tick),
                        }),
                        ui.button({
                            key: "fleet-pause",
                            text: "Pause",
                            variant: "neutral",
                            size: "small",
                            disabled: !model.canAct,
                            onPress: view.Handler(handlers.pause),
                        }),
                        ui.button({
                            key: "fleet-resume",
                            text: "Resume",
                            variant: "neutral",
                            size: "small",
                            disabled: !model.canAct,
                            onPress: view.Handler(handlers.resume),
                        }),
                    ]),
                ])
            })
        },
    }
}

module.exports = { COMMAND_ID, PANEL_ID, createPsychoscriptHost, mapResponse }
