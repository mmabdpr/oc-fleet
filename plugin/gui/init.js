/**
 * @typedef {object} Timer
 * @property {() => void} clear
 */

/**
 * @typedef {object} SignalPort
 * @property {() => void} fire
 * @property {() => number} version
 */

/**
 * @typedef {"default" | "success" | "warning" | "error"} NotifyVariant
 */

/**
 * @typedef {object} RpcRequest
 * @property {string} rpcId
 * @property {string} method
 * @property {Record<string, unknown>} input
 * @property {string} directory
 */

/**
 * @typedef {object} HostResponse
 * @property {boolean} ok
 * @property {number} status
 * @property {unknown} [json]
 * @property {string} text
 * @property {string} [error]
 */

/**
 * @typedef {object} RpcTransport
 * @property {(request: RpcRequest) => Promise<HostResponse>} send
 */

/**
 * @typedef {object} BridgeTimers
 * @property {(run: () => void, ms: number) => Timer} setTimer
 * @property {(handle: Timer) => void} clearTimer
 */

/**
 * @typedef {object} BridgeOptions
 * @property {RpcTransport} transport
 * @property {BridgeTimers} timers
 */

/**
 * @typedef {object} BridgeQuery
 * @property {(root: string) => Promise<unknown>} ping
 * @property {(root: string) => Promise<unknown>} loop
 * @property {(root: string, method: string, params?: Record<string, unknown>) => Promise<unknown>} call
 */

/**
 * @typedef {object} BridgeCommand
 * @property {(root: string, options?: { force?: boolean, parent?: string }) => Promise<unknown>} tick
 * @property {(root: string, options?: { expectedSession?: string, parent?: string }) => Promise<unknown>} restartLoop
 * @property {(root: string) => Promise<unknown>} pause
 * @property {(root: string) => Promise<unknown>} resume
 * @property {(root: string) => Promise<unknown>} ensure
 * @property {(root: string, method: string, params?: Record<string, unknown>) => Promise<unknown>} call
 */

/**
 * @typedef {object} BridgeApi
 * @property {BridgeQuery} query
 * @property {BridgeCommand} command
 */

/**
 * @typedef {object} BridgeModule
 * @property {(options: BridgeOptions) => BridgeApi} createRpcBridge
 */

/**
 * @typedef {object} BoardModelModule
 * @property {(state: unknown, signalVersion: number) => unknown} boardModel
 * @property {unknown} PANEL_DESIGN_TOKENS
 */

/**
 * @typedef {object} SessionRef
 * @property {string} id
 * @property {string} directory
 */

/**
 * @typedef {object} OpenSessionData
 * @property {string} sessionId
 * @property {string} directory
 */

/**
 * @typedef {object} DialogData
 * @property {string} [sessionId]
 * @property {string} [directory]
 * @property {string} [title]
 * @property {string} [body]
 */

/**
 * @typedef {object} DialogProps
 * @property {DialogData} [data]
 */

/**
 * @typedef {object} DialogSpec
 * @property {string} id
 * @property {string} title
 * @property {string} [size]
 * @property {() => void} [onDismiss]
 * @property {(view: unknown, props: DialogProps) => unknown} render
 */

/**
 * @typedef {object} PanelProps
 * @property {string} [sessionId]
 * @property {string} [directory]
 * @property {"side" | "mobile"} placement
 * @property {number} width
 */

/**
 * @typedef {object} PanelSpec
 * @property {string} id
 * @property {string} title
 * @property {string} [description]
 * @property {string} [icon]
 * @property {number} [order]
 * @property {{ title: string, order: number, kind: string, icon?: string }} [mobile]
 * @property {(view: unknown, props: PanelProps) => unknown} render
 * @property {(props: PanelProps) => void} [onFocus]
 */

/**
 * @typedef {object} CommandSpec
 * @property {string} id
 * @property {string} title
 * @property {string} [description]
 * @property {string} [keywords]
 * @property {string} [section]
 * @property {{ name: string }} [slash]
 * @property {() => unknown} run
 */

/**
 * @typedef {object} PromptDialogOptions
 * @property {string} title
 * @property {string} [placeholder]
 * @property {string} [initial]
 */

/**
 * @typedef {object} SelectDialogOptions
 * @property {string} title
 * @property {Array<{ value: string, label: string }>} options
 * @property {string} [value]
 */

/**
 * @typedef {object} ConfirmDialogOptions
 * @property {string} title
 * @property {string} [body]
 * @property {string} [confirmLabel]
 * @property {boolean} [destructive]
 */

/**
 * @typedef {object} AlertDialogOptions
 * @property {string} title
 * @property {string} [body]
 */

/**
 * @typedef {object} DialogPorts
 * @property {(options: PromptDialogOptions) => Promise<string | null | undefined>} prompt
 * @property {(options: SelectDialogOptions) => Promise<string | null | undefined>} select
 * @property {(options: ConfirmDialogOptions) => Promise<boolean>} confirm
 * @property {(options: AlertDialogOptions) => Promise<void>} alert
 */

/**
 * @typedef {object} TaskDialogPort
 * @property {(data: OpenSessionData) => void} open
 * @property {() => void} close
 */

/**
 * @typedef {object} TextDialogPort
 * @property {() => void} close
 * @property {() => void} dismiss
 */

/**
 * @typedef {object} SurfaceAvailability
 * @property {boolean} narrow
 * @property {boolean} hasShellTab
 */

/**
 * @typedef {object} ViewPorts
 * @property {(data: OpenSessionData) => void} openSide
 * @property {(data: OpenSessionData) => void} openPopup
 * @property {() => void} closePopup
 * @property {() => boolean} panelOpen
 */

/**
 * @typedef {object} TaskPort
 * @property {(callback: () => unknown) => unknown} spawn
 * @property {(seconds: number, callback: () => unknown) => unknown} delay
 * @property {(handle: unknown) => void} cancel
 */

/**
 * @typedef {object} HostContext
 * @property {(name: string) => unknown} GetService
 * @property {() => SignalPort} CreateSignal
 * @property {{ Connect: (listener: (reason: string) => void) => { Disconnect: () => void } }} Disposing
 * @property {(spec: PanelSpec) => unknown} AddPanel
 * @property {(spec: CommandSpec) => unknown} AddCommand
 * @property {(spec: DialogSpec) => unknown} AddDialog
 */

/**
 * @typedef {object} HostApi
 * @property {RpcTransport} transport
 * @property {DialogPorts} dialogs
 * @property {SignalPort} signal
 * @property {(callback: () => unknown) => void} spawn
 * @property {{ every: (callback: () => void, ms: number) => Timer, once: (callback: () => void, ms: number) => Timer }} timers
 * @property {(text: string, variant?: NotifyVariant) => void} notify
 * @property {() => SessionRef | null} routedSession
 * @property {() => void} togglePanel
 * @property {(data: OpenSessionData) => void} openSide
 * @property {() => boolean} panelOpen
 * @property {() => void} panelShown
 * @property {(data: OpenSessionData) => void} openPopup
 * @property {() => void} closePopup
 * @property {() => void} dialogDismissed
 * @property {TaskDialogPort} taskDialog
 * @property {TextDialogPort} textDialog
 * @property {(sessionId: string) => SurfaceAvailability} availability
 * @property {(sessionId: string) => void} openSession
 * @property {(listener: (session: SessionRef | null) => void) => void} onRoutedChanged
 * @property {(spec: PanelSpec) => unknown} addPanel
 * @property {(spec: CommandSpec) => unknown} addCommand
 * @property {(spec: DialogSpec) => unknown} addDialog
 * @property {(view: unknown, model: unknown, handlers: BoardViewHandlers) => unknown} renderBoard
 * @property {(view: unknown, model: unknown, handlers: BoardViewHandlers) => unknown} renderTaskDetail
 * @property {(view: unknown, data: unknown, handlers: { close: () => void }) => unknown} renderTextDialog
 */

/**
 * @typedef {object} HostModule
 * @property {string} COMMAND_ID
 * @property {string} DIALOG_ID
 * @property {string} TASK_DIALOG_ID
 * @property {string} TEXT_DIALOG_ID
 * @property {string} PANEL_ID
 * @property {(ctx: HostContext, ui: Record<string, unknown>, task: TaskPort, tokens: unknown) => HostApi} createPsychoscriptHost
 */

/**
 * @typedef {object} PluginModule
 * @property {(setup: (ctx: HostContext) => void) => unknown} defineWindow
 */

/**
 * @typedef {object} RuleRef
 * @property {string} id
 * @property {string} [title]
 * @property {string} [text]
 */

/**
 * @typedef {object} AttachmentRef
 * @property {string} id
 * @property {string} [displayName]
 * @property {string} [mediaType]
 * @property {string} [storagePath]
 * @property {string} [sha256]
 * @property {number} [byteSize]
 */

/**
 * @typedef {object} BoardViewHandlers
 * @property {() => void} refresh
 * @property {() => void} loopMenu
 * @property {() => void} showLoad
 * @property {() => void} tick
 * @property {() => void} resume
 * @property {() => void} add
 * @property {() => void} search
 * @property {() => void} clearFilter
 * @property {(mode: string) => void} setView
 * @property {(lane: string) => void} setLane
 * @property {(column: string) => void} toggleGroup
 * @property {() => void} filterMenu
 * @property {() => void} sortMenu
 * @property {(column: string) => void} chooseColumnTags
 * @property {(column: string) => void} chooseSort
 * @property {(column: string) => void} flipSort
 * @property {() => void} switchView
 * @property {(id: string) => void} openTask
 * @property {(id: string) => void} openLinkedTask
 * @property {() => void} taskActions
 * @property {() => void} fleetActions
 * @property {() => void} closeRules
 * @property {() => void} refreshRules
 * @property {() => void} closeGlossary
 * @property {() => void} refreshGlossary
 * @property {() => void} addRule
 * @property {(rule: RuleRef) => void} updateRule
 * @property {(rule: RuleRef) => void} archiveRule
 * @property {() => void} reviewRules
 * @property {() => void} closeDetail
 * @property {() => void} addAttachment
 * @property {(attachment: AttachmentRef) => void} openAttachment
 * @property {(attachment: AttachmentRef) => void} removeAttachment
 * @property {() => void} refreshDetail
 * @property {(tab: string) => void} setDetailTab
 * @property {(direction: string) => void} stepDetail
 * @property {() => void} backDetail
 * @property {(id: string, index: number) => void} jumpDetail
 */

/**
 * @typedef {object} BoardState
 * @property {string} sessionId
 * @property {string} directory
 */

/**
 * @typedef {object} ShellLoopState
 * @property {boolean} paused
 * @property {number} ticks
 * @property {string} [parent]
 */

/**
 * @typedef {object} ShellState
 * @property {"idle" | "loading" | "ready" | "error"} phase
 * @property {string} directory
 * @property {boolean} initialized
 * @property {ShellLoopState | null} loop
 * @property {string} notice
 * @property {NotifyVariant} [noticeVariant]
 * @property {string} error
 * @property {boolean} busy
 * @property {number} version
 */

/**
 * @typedef {"side" | "mobile" | "popup"} Placement
 */

/**
 * @typedef {object} ShellPorts
 * @property {BridgeApi} bridge
 * @property {(state: ShellState) => void} onChange
 */

/**
 * @typedef {object} ShellController
 * @property {() => ShellState} state
 * @property {(directory: unknown) => Promise<ShellState>} refresh
 * @property {(parent?: string) => Promise<ShellState>} runTick
 * @property {() => Promise<ShellState>} pauseFleet
 * @property {() => Promise<ShellState>} resumeFleet
 */

/**
 * @typedef {object} ShellModule
 * @property {(ports: ShellPorts) => ShellController} createShellController
 */

/**
 * @typedef {object} BoardController
 * @property {() => BoardState} state
 * @property {(directory: string) => Promise<unknown>} refresh
 * @property {() => Promise<unknown>} backgroundRefresh
 * @property {(session: SessionRef | null) => Promise<unknown>} focus
 * @property {(session?: SessionRef | null) => Promise<unknown>} runTick
 * @property {() => Promise<unknown>} pauseFleet
 * @property {() => Promise<unknown>} resumeFleet
 * @property {(session: SessionRef) => Promise<unknown>} restartLoop
 * @property {() => Promise<unknown>} add
 * @property {() => Promise<unknown>} search
 * @property {() => BoardState} clearFilter
 * @property {(mode: string) => BoardState} setDisplayView
 * @property {(lane: string) => BoardState} setLane
 * @property {(column: string) => BoardState} toggleGroup
 * @property {(tab: string) => BoardState} setDetailTab
 * @property {() => Promise<unknown>} filterMenu
 * @property {() => Promise<unknown>} sortMenu
 * @property {() => Promise<unknown>} showLoad
 * @property {(session: SessionRef | null) => Promise<unknown>} loopMenu
 * @property {() => Promise<unknown>} chooseBoardTags
 * @property {(column: string) => Promise<unknown>} chooseColumnTags
 * @property {(column: string) => Promise<unknown>} chooseSort
 * @property {(column: string) => BoardState} flipSort
 * @property {() => BoardState} toggleSync
 * @property {() => Promise<unknown>} refreshRules
 * @property {() => BoardState} closeRules
 * @property {() => Promise<unknown>} refreshGlossary
 * @property {() => BoardState} closeGlossary
 * @property {() => Promise<unknown>} addRule
 * @property {(rule: RuleRef) => Promise<unknown>} updateRule
 * @property {(rule: RuleRef) => Promise<unknown>} archiveRule
 * @property {() => Promise<unknown>} reviewRules
 * @property {(id: string) => Promise<unknown>} openTask
 * @property {(id: string) => Promise<unknown>} openLinkedTask
 * @property {() => BoardState} closeDetail
 * @property {() => Promise<unknown>} addAttachment
 * @property {(attachment: AttachmentRef) => Promise<unknown>} openAttachment
 * @property {(attachment: AttachmentRef) => Promise<unknown>} removeAttachment
 * @property {() => Promise<unknown>} refreshDetail
 * @property {() => Promise<unknown>} backDetail
 * @property {(direction: string) => Promise<unknown>} stepDetail
 * @property {(id: string, index: number) => Promise<unknown>} jumpDetail
 * @property {() => Promise<unknown>} dismissDetail
 * @property {() => Promise<unknown>} context
 * @property {() => Promise<unknown>} fleetActions
 * @property {(session: SessionRef) => Promise<unknown>} openView
 * @property {(session: SessionRef | null) => Promise<unknown>} switchView
 */

/**
 * @typedef {object} BoardControllerModule
 * @property {(ports: BoardControllerPorts) => BoardController} createBoardController
 */

/**
 * @typedef {object} BoardControllerPorts
 * @property {BridgeApi} bridge
 * @property {(ports: ShellPorts) => ShellController} shellFactory
 * @property {BoardModelModule} model
 * @property {DialogPorts} dialogs
 * @property {(text: string, variant?: NotifyVariant) => void} notify
 * @property {{ openSession: (sessionId: string) => void }} tabs
 * @property {ViewPorts} view
 * @property {TaskDialogPort} taskDialog
 * @property {{ availability: (sessionId: string) => SurfaceAvailability }} surface
 * @property {(state: BoardState) => void} onChange
 */

// Host-injected globals and modules sit outside the TypeScript project; cross
// that untyped boundary through unknown before narrowing to the adapter port.
/**
 * @param {unknown} value
 * @returns {unknown}
 */
function asUnknown(value) {
    return value
}

const plugin = /** @type {PluginModule} */ (require("@opencode/plugin"))
const ui = /** @type {Record<string, unknown>} */ (asUnknown(require("@opencode/ui")))
const { createRpcBridge } = /** @type {BridgeModule} */ (require("./bridge"))
const { createBoardController } = /** @type {BoardControllerModule} */ (require("./board-controller"))
const boardModelModule = /** @type {BoardModelModule} */ (require("./board-model"))
const { createPsychoscriptHost, COMMAND_ID, DIALOG_ID, TASK_DIALOG_ID, TEXT_DIALOG_ID, PANEL_ID } =
    /** @type {HostModule} */ (require("./host"))
const { createShellController } = /** @type {ShellModule} */ (require("./shell"))

const BACKGROUND_REFRESH_MS = 5000

module.exports = plugin.defineWindow((ctx) => {
    const host = createPsychoscriptHost(
        ctx,
        ui,
        /** @type {TaskPort} */ (asUnknown(task)),
        boardModelModule.PANEL_DESIGN_TOKENS,
    )
    let touchTargets = false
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
    /** @type {Timer | null} */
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

    /**
     * @param {SessionRef} session
     * @returns {BoardViewHandlers}
     */
    function handlersFor(session) {
        return {
            refresh: () => host.spawn(() => controller.refresh(session.directory)),
            loopMenu: () => host.spawn(() => controller.loopMenu(session)),
            showLoad: () => host.spawn(() => controller.showLoad()),
            tick: () => host.spawn(() => controller.runTick()),
            resume: () => host.spawn(() => controller.resumeFleet()),
            add: () => host.spawn(() => controller.add()),
            search: () => host.spawn(() => controller.search()),
            clearFilter: () => controller.clearFilter(),
            setView: (mode) => controller.setDisplayView(mode),
            setLane: (lane) => controller.setLane(lane),
            toggleGroup: (column) => controller.toggleGroup(column),
            filterMenu: () => host.spawn(() => controller.filterMenu()),
            sortMenu: () => host.spawn(() => controller.sortMenu()),
            chooseColumnTags: (column) => host.spawn(() => controller.chooseColumnTags(column)),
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
            setDetailTab: (tab) => controller.setDetailTab(tab),
            stepDetail: (direction) => host.spawn(() => controller.stepDetail(direction)),
            backDetail: () => host.spawn(() => controller.backDetail()),
            jumpDetail: (id, index) => host.spawn(() => controller.jumpDetail(id, index)),
        }
    }

    /**
     * @param {{ sessionId?: string, directory?: string }} props
     * @returns {SessionRef}
     */
    function sessionFrom(props) {
        const state = controller.state()
        return {
            id: props.sessionId || state.sessionId,
            directory: props.directory || state.directory,
        }
    }

    /**
     * @param {SessionRef} session
     * @param {Placement} placement
     * @param {number | undefined} width
     * @returns {unknown}
     */
    function boardModelFor(session, placement, width) {
        const state = controller.state()
        return boardModelModule.boardModel(
            {
                ...state,
                directory: session.directory,
                sessionId: session.id,
                placement,
                width,
                touchTargets: touchTargets || placement === "mobile",
            },
            host.signal.version(),
        )
    }

    /**
     * @param {unknown} view
     * @param {{ sessionId?: string, directory?: string }} props
     * @param {Placement} placement
     * @param {number | undefined} width
     * @returns {unknown}
     */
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
            host.renderTextDialog(
                view,
                { ...(props.data || {}), touchTargets },
                { close: () => host.textDialog.close() },
            ),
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

    /**
     * @param {() => unknown} action
     * @returns {void}
     */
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
            touchTargets = props.placement === "mobile"
            return render(view, props, props.placement, props.width)
        },
        onFocus: (props) => {
            startBackgroundRefresh()
            const session = sessionFrom(props)
            host.spawn(() => controller.focus(session))
        },
    })
})
