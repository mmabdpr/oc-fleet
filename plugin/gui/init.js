/* eslint-disable @typescript-eslint/no-require-imports -- Psychoscript modules are zero-build CommonJS */
/* global module, require, task */

const plugin = require("@opencode/plugin")
const ui = require("@opencode/ui")
const { createRpcBridge } = require("./bridge")
const { createBoardController } = require("./board-controller")
const boardModelModule = require("./board-model")
const { createPsychoscriptHost, COMMAND_ID, DIALOG_ID, PANEL_ID } = require("./host")
const { createShellController } = require("./shell")

module.exports = plugin.defineWindow((ctx) => {
    const host = createPsychoscriptHost(ctx, ui, task)
    const bridge = createRpcBridge({ transport: host.transport })
    const controller = createBoardController({
        bridge,
        shellFactory: createShellController,
        model: boardModelModule,
        dialogs: host.dialogs,
        notify: (text, variant) => host.notify(text, variant),
        tabs: {
            openSession(sessionId) {
                host.openSession(sessionId)
            },
        },
        view: {
            openSide(data) {
                host.openSide(data)
            },
            openPopup(data) {
                host.openPopup(data)
            },
            closePopup() {
                host.closePopup()
            },
        },
        surface: {
            availability(sessionId) {
                return host.availability(sessionId)
            },
        },
        onChange: () => {
            host.signal.fire()
        },
    })

    function handlersFor(session) {
        return {
            refresh: () => host.spawn(() => controller.refresh(session.directory)),
            tick: () => host.spawn(() => controller.runTick()),
            pause: () => host.spawn(() => controller.pauseFleet()),
            resume: () => host.spawn(() => controller.resumeFleet()),
            add: () => host.spawn(() => controller.add()),
            search: () => host.spawn(() => controller.search()),
            clearFilter: () => controller.clearFilter(),
            toggleSync: () => controller.toggleSync(),
            chooseSort: (column) => host.spawn(() => controller.chooseSort(column)),
            flipSort: (column) => controller.flipSort(column),
            switchView: () => host.spawn(() => controller.switchView(session)),
            openTask: (id) => host.spawn(() => controller.openTask(id)),
            taskActions: () => host.spawn(() => controller.taskActions()),
            fleetActions: () => host.spawn(() => controller.fleetActions()),
            openRules: () => host.spawn(() => controller.openRules()),
            closeRules: () => controller.closeRules(),
            refreshRules: () => host.spawn(() => controller.refreshRules()),
            addRule: () => host.spawn(() => controller.addRule()),
            archiveRule: (rule) => host.spawn(() => controller.archiveRule(rule)),
            closeDetail: () => controller.closeDetail(),
            refreshDetail: () => host.spawn(() => controller.refreshDetail()),
            backDetail: () => host.spawn(() => controller.backDetail()),
            jumpDetail: (id, index) => host.spawn(() => controller.jumpDetail(id, index)),
            openLoop: () => controller.openLoop(),
            openCoordinator: () => controller.openCoordinator(),
        }
    }

    function sessionFrom(props) {
        const state = controller.state()
        return {
            id: props.sessionId || state.sessionId,
            directory: props.directory || state.directory,
        }
    }

    function render(view, props, placement) {
        const session = sessionFrom(props)
        const state = controller.state()
        const model = boardModelModule.boardModel(
            {
                ...state,
                directory: session.directory,
                sessionId: session.id,
                placement,
            },
            host.signal.version(),
        )
        return host.renderBoard(view, model, handlersFor(session))
    }

    host.onRoutedChanged((session) => {
        if (session && session.directory) {
            host.spawn(() => controller.focus({ id: session.id, directory: session.directory }))
        }
    })

    host.addDialog({
        id: DIALOG_ID,
        title: "Fleet board",
        size: "x-large",
        render: (view, props) => {
            const data = props.data || {}
            return render(view, data, "side")
        },
    })

    host.addCommand({
        id: COMMAND_ID,
        title: "Fleet: Toggle panel",
        description: "Open the Fleet board panel in any layout",
        keywords: "fleet board tasks",
        section: "session",
        slash: { name: "fleet" },
        run: () => {
            const session = host.routedSession()
            if (!session) {
                host.togglePanel()
                return
            }
            host.spawn(() => controller.openView(session))
        },
    })

    host.addCommand({
        id: "view",
        title: "Fleet: Switch board view",
        description: "Toggle the Fleet board between the side panel and popup",
        keywords: "fleet board side panel popup",
        section: "session",
        run: () => {
            host.spawn(() => controller.switchView(host.routedSession()))
        },
    })

    host.addCommand({
        id: "run",
        title: "Fleet: Run tick",
        description: "Advance the Fleet board loop once",
        keywords: "fleet tick run",
        section: "session",
        run: () => host.spawn(() => controller.runTick()),
    })

    host.addCommand({
        id: "add",
        title: "Fleet: Add task",
        description: "Add a task to the Fleet board",
        keywords: "fleet add task",
        section: "session",
        run: () => host.spawn(() => controller.add()),
    })

    host.addCommand({
        id: "pause",
        title: "Fleet: Pause auto ticks",
        description: "Pause automatic Fleet loop ticks",
        keywords: "fleet pause",
        section: "session",
        run: () => host.spawn(() => controller.pauseFleet()),
    })

    host.addCommand({
        id: "resume",
        title: "Fleet: Resume auto ticks",
        description: "Resume automatic Fleet loop ticks",
        keywords: "fleet resume",
        section: "session",
        run: () => host.spawn(() => controller.resumeFleet()),
    })

    host.addCommand({
        id: "context",
        title: "Fleet: Show context",
        description: "Show the current Fleet repository context",
        keywords: "fleet context status",
        section: "session",
        run: () => host.spawn(() => controller.context()),
    })

    host.addPanel({
        id: PANEL_ID,
        title: "Fleet",
        description: "Fleet board",
        icon: "window-analytics",
        order: 40,
        mobile: { title: "Fleet", order: 40, kind: "drawer", icon: "window-analytics" },
        render: (view, props) => render(view, props, props.placement || "side"),
        onFocus: (props) => {
            const session = sessionFrom(props)
            host.spawn(() => controller.focus(session))
        },
    })
})
