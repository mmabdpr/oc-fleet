/* eslint-disable @typescript-eslint/no-require-imports -- Psychoscript modules are zero-build CommonJS */
/* global module, require */

const plugin = require("@opencode/plugin")
const ui = require("@opencode/ui")
const { createRpcBridge } = require("./bridge")
const { createPsychoscriptHost, COMMAND_ID, PANEL_ID } = require("./host")
const { createShellController, panelModel } = require("./shell")

module.exports = plugin.defineWindow((ctx) => {
    const host = createPsychoscriptHost(ctx, ui, globalThis.task)
    const bridge = createRpcBridge({ transport: host.transport })
    const controller = createShellController({
        bridge,
        onChange: () => {
            host.signal.fire()
        },
    })

    host.onRoutedChanged((session) => {
        if (session && session.directory) {
            host.spawn(() => controller.refresh(session.directory))
        }
    })

    host.addCommand({
        id: COMMAND_ID,
        title: "Fleet: Toggle panel",
        description: "Open the Fleet board panel in any layout",
        keywords: "fleet board tasks",
        section: "session",
        slash: { name: "fleet" },
        requiresSession: true,
        run: () => {
            host.togglePanel()
        },
    })

    host.addPanel({
        id: PANEL_ID,
        title: "Fleet",
        description: "Fleet board shell",
        icon: "window-analytics",
        order: 40,
        mobile: { title: "Fleet", order: 40, kind: "drawer", icon: "window-analytics" },
        render: (view, props) =>
            host.renderPanel(view, panelModel(controller.state(), host.signal.version()), {
                refresh: () => host.spawn(() => controller.refresh(props.directory)),
                tick: () => host.spawn(() => controller.runTick()),
                pause: () => host.spawn(() => controller.pauseFleet()),
                resume: () => host.spawn(() => controller.resumeFleet()),
            }),
        onFocus: (props) => {
            host.spawn(() => controller.refresh(props.directory))
        },
    })
})
