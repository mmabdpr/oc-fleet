/* eslint-disable @typescript-eslint/no-require-imports -- Psychoscript modules are zero-build CommonJS */
/* global module, require, task */

const plugin = require("@opencode/plugin")
const ui = require("@opencode/ui")
const { createRpcBridge } = require("./bridge")
const { createBoardController } = require("./board-controller")
const boardModelModule = require("./board-model")
const { createPsychoscriptHost, COMMAND_ID, DIALOG_ID, TASK_DIALOG_ID, TEXT_DIALOG_ID, PANEL_ID } = require("./host")
const { createShellController } = require("./shell")

const BACKGROUND_REFRESH_MS = 5000

module.exports = plugin.defineWindow((ctx) => {
    const host = createPsychoscriptHost(ctx, ui, task)
    const bridge = createRpcBridge({
        transport: host.transport,
        timers: {
            setTimer(run, ms) {
                return host.timers.once(run, ms)
            },
            clearTimer(handle) {
                handle.clear()
            },
        },
    })
    let backgroundTimer = null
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
            openSide: host.openSide,
            openPopup: host.openPopup,
            closePopup: host.closePopup,
            panelOpen: host.panelOpen,
        },
        taskDialog: host.taskDialog,
        surface: {
            availability: host.availability,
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
            chooseBoardTags: () => host.spawn(() => controller.chooseBoardTags()),
            chooseColumnTags: (column) => host.spawn(() => controller.chooseColumnTags(column)),
            toggleSync: () => controller.toggleSync(),
            chooseSort: (column) => host.spawn(() => controller.chooseSort(column)),
            flipSort: (column) => controller.flipSort(column),
            switchView: () => host.spawn(() => controller.switchView(session)),
            openTask: (id) => host.spawn(() => controller.openTask(id)),
            openLinkedTask: (id) => host.spawn(() => controller.openLinkedTask(id)),
            fleetActions: () => host.spawn(() => controller.fleetActions()),
            closeRules: () => controller.closeRules(),
            refreshRules: () => host.spawn(() => controller.refreshRules()),
            closeGlossary: () => controller.closeGlossary(),
            refreshGlossary: () => host.spawn(() => controller.refreshGlossary()),
            addRule: () => host.spawn(() => controller.addRule()),
            updateRule: (rule) => host.spawn(() => controller.updateRule(rule)),
            archiveRule: (rule) => host.spawn(() => controller.archiveRule(rule)),
            reviewRules: () => host.spawn(() => controller.reviewRules()),
            closeDetail: () => controller.closeDetail(),
            addAttachment: () => host.spawn(() => controller.addAttachment()),
            openAttachment: (attachment) => host.spawn(() => controller.openAttachment(attachment)),
            removeAttachment: (attachment) => host.spawn(() => controller.removeAttachment(attachment)),
            refreshDetail: () => host.spawn(() => controller.refreshDetail()),
            backDetail: () => host.spawn(() => controller.backDetail()),
            jumpDetail: (id, index) => host.spawn(() => controller.jumpDetail(id, index)),
            openLoop: () => controller.openLoop(),
            openOrchestrator: () => controller.openOrchestrator(),
        }
    }

    function sessionFrom(props) {
        const state = controller.state()
        return {
            id: props.sessionId || state.sessionId,
            directory: props.directory || state.directory,
        }
    }

    function boardModelFor(session, placement, width) {
        const state = controller.state()
        return boardModelModule.boardModel(
            {
                ...state,
                directory: session.directory,
                sessionId: session.id,
                placement,
                width,
            },
            host.signal.version(),
        )
    }

    function render(view, props, placement, width) {
        const session = sessionFrom(props)
        return host.renderBoard(view, boardModelFor(session, placement, width), handlersFor(session))
    }

    function startBackgroundRefresh() {
        if (backgroundTimer !== null) return
        backgroundTimer = host.timers.every(() => {
            host.spawn(() => controller.backgroundRefresh())
        }, BACKGROUND_REFRESH_MS)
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
        onDismiss: () => host.dialogDismissed(),
        render: (view, props) => {
            const data = props.data || {}
            startBackgroundRefresh()
            return render(view, data, "popup", undefined)
        },
    })

    host.addDialog({
        id: TASK_DIALOG_ID,
        title: "Task details",
        size: "x-large",
        onDismiss: () => {
            host.dialogDismissed()
            host.spawn(() => controller.dismissDetail())
        },
        render: (view, props) => {
            const data = props.data || {}
            startBackgroundRefresh()
            const session = sessionFrom(data)
            return host.renderTaskDetail(view, boardModelFor(session, "popup", undefined), handlersFor(session))
        },
    })

    host.addDialog({
        id: TEXT_DIALOG_ID,
        title: "Fleet details",
        size: "x-large",
        onDismiss: () => host.textDialog.dismiss(),
        render: (view, props) =>
            host.renderTextDialog(view, props.data || {}, { close: () => host.textDialog.close() }),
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

    function routedAction(action) {
        return host.spawn(async () => {
            const session = host.routedSession()
            if (session) await controller.focus(session)
            return action()
        })
    }

    host.addCommand({
        id: "run",
        title: "Fleet: Run tick",
        description: "Advance the Fleet board loop once",
        keywords: "fleet tick run",
        section: "session",
        run: () => routedAction(() => controller.runTick()),
    })

    host.addCommand({
        id: "add",
        title: "Fleet: Add task",
        description: "Add a task to the Fleet board",
        keywords: "fleet add task",
        section: "session",
        run: () => routedAction(() => controller.add()),
    })

    host.addCommand({
        id: "pause",
        title: "Fleet: Pause auto ticks",
        description: "Pause automatic Fleet loop ticks",
        keywords: "fleet pause",
        section: "session",
        run: () => routedAction(() => controller.pauseFleet()),
    })

    host.addCommand({
        id: "resume",
        title: "Fleet: Resume auto ticks",
        description: "Resume automatic Fleet loop ticks",
        keywords: "fleet resume",
        section: "session",
        run: () => routedAction(() => controller.resumeFleet()),
    })

    host.addCommand({
        id: "context",
        title: "Fleet: Workspace context",
        description: "Show the current Fleet workspace context",
        keywords: "fleet context status",
        section: "session",
        run: () => routedAction(() => controller.context()),
    })

    host.addPanel({
        id: PANEL_ID,
        title: "Fleet",
        description: "Fleet board",
        icon: "window-analytics",
        order: 40,
        mobile: { title: "Fleet", order: 40, kind: "drawer", icon: "window-analytics" },
        render: (view, props) => {
            host.panelShown()
            return render(view, props, props.placement, props.width)
        },
        onFocus: (props) => {
            startBackgroundRefresh()
            const session = sessionFrom(props)
            host.spawn(() => controller.focus(session))
        },
    })
})
