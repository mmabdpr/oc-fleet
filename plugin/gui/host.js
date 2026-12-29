/**
 * @typedef {object} Disposable
 * @property {() => void} Disconnect
 */

/**
 * @typedef {object} SignalPort
 * @property {() => void} Fire
 * @property {() => number} Version
 */

/**
 * @typedef {object} HostContext
 * @property {(name: string) => unknown} GetService
 * @property {() => SignalPort} CreateSignal
 * @property {{ Connect: (listener: (reason: string) => void) => Disposable }} Disposing
 * @property {(spec: unknown) => unknown} AddPanel
 * @property {(spec: unknown) => unknown} AddCommand
 * @property {(spec: unknown) => unknown} AddDialog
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
 * @typedef {object} ServerService
 * @property {(rpcId: string, method: string, input: Record<string, unknown>, options: { directory: string }) => Promise<HostResponse>} RpcAsync
 */

/**
 * @typedef {object} LayoutService
 * @property {(panelId: string, options: { transition: string }) => void} TogglePanel
 * @property {(panelId: string, options: { sessionId: string, transition: string }) => void} OpenPanel
 * @property {() => boolean} Narrow
 */

/**
 * @typedef {object} RoutedSession
 * @property {string} id
 * @property {string} directory
 */

/**
 * @typedef {object} SessionsService
 * @property {() => RoutedSession | null} Routed
 * @property {{ Connect: (listener: (session: RoutedSession | null) => void) => Disposable }} RoutedChanged
 */

/**
 * @typedef {object} TabRecord
 * @property {string} [id]
 * @property {string} [sessionId]
 */

/**
 * @typedef {object} TabsService
 * @property {() => TabRecord[]} List
 * @property {(spec: { sessionId: string, focus: boolean }) => unknown} Open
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
 * @typedef {object} DialogService
 * @property {(id: string, data?: unknown) => void} Open
 * @property {() => void} Close
 * @property {(options: PromptDialogOptions) => Promise<string | null | undefined>} PromptAsync
 * @property {(options: SelectDialogOptions) => Promise<string | null | undefined>} SelectAsync
 * @property {(options: ConfirmDialogOptions) => Promise<boolean>} ConfirmAsync
 * @property {(options: AlertDialogOptions) => Promise<void>} AlertAsync
 */

/**
 * @typedef {"default" | "success" | "error" | "loading"} ToastVariant
 */

/**
 * @typedef {"default" | "success" | "warning" | "error"} NoticeVariant
 */

/**
 * @typedef {object} ToastService
 * @property {(spec: { title: string, variant?: ToastVariant, icon?: string }) => unknown} Show
 */

/**
 * @typedef {object} TaskHandle
 * @property {() => void} cancel
 */

/**
 * @typedef {object} TaskPort
 * @property {(callback: () => unknown) => unknown} spawn
 * @property {(seconds: number, callback: () => unknown) => TaskHandle} delay
 * @property {(handle: TaskHandle) => void} cancel
 */

/**
 * @typedef {object} Timer
 * @property {() => void} clear
 */

/**
 * @typedef {object} CreatedView
 * @property {(ui: unknown, view: unknown, model: unknown, handlers: unknown) => unknown} renderBoard
 * @property {(ui: unknown, view: unknown, model: unknown, handlers: unknown) => unknown} renderTaskDetail
 * @property {(ui: unknown, view: unknown, data: unknown, handlers: unknown) => unknown} renderTextDialog
 */

/**
 * @typedef {object} ViewModule
 * @property {(tokens: unknown) => CreatedView} createView
 */

/**
 * @typedef {object} OpenDialog
 * @property {string} id
 * @property {unknown} data
 */

/**
 * @typedef {object} PendingText
 * @property {(value?: void | PromiseLike<void>) => void} resolve
 * @property {OpenDialog | null} previous
 */

/**
 * @typedef {object} OpenSessionData
 * @property {string} sessionId
 * @property {string} directory
 */

/**
 * @typedef {object} HostApi
 * @property {RpcTransport} transport
 * @property {{
 *   prompt: (options: PromptDialogOptions) => Promise<string | null | undefined>,
 *   select: (options: SelectDialogOptions) => Promise<string | null | undefined>,
 *   confirm: (options: ConfirmDialogOptions) => Promise<boolean>,
 *   alert: (options: AlertDialogOptions) => Promise<void>,
 * }} dialogs
 * @property {{ fire: () => void, version: () => number }} signal
 * @property {(callback: () => unknown) => void} spawn
 * @property {{
 *   every: (callback: () => void, ms: number) => Timer,
 *   once: (callback: () => void, ms: number) => Timer,
 * }} timers
 * @property {(text: string, variant?: NoticeVariant) => void} notify
 * @property {() => RoutedSession | null} routedSession
 * @property {() => void} togglePanel
 * @property {(data: OpenSessionData) => void} openSide
 * @property {() => boolean} panelOpen
 * @property {() => void} panelShown
 * @property {(data: OpenSessionData) => void} openPopup
 * @property {() => void} closePopup
 * @property {() => void} dialogDismissed
 * @property {{ open: (data: OpenSessionData) => void, close: () => void }} taskDialog
 * @property {{ close: () => void, dismiss: () => void }} textDialog
 * @property {(sessionId: string) => { narrow: boolean, hasShellTab: boolean }} availability
 * @property {(sessionId: string) => void} openSession
 * @property {(listener: (session: RoutedSession | null) => void) => void} onRoutedChanged
 * @property {(spec: unknown) => unknown} addPanel
 * @property {(spec: unknown) => unknown} addCommand
 * @property {(spec: unknown) => unknown} addDialog
 * @property {(view: unknown, model: unknown, handlers: unknown) => unknown} renderBoard
 * @property {(view: unknown, model: unknown, handlers: unknown) => unknown} renderTaskDetail
 * @property {(view: unknown, data: unknown, handlers: unknown) => unknown} renderTextDialog
 */

const { createView } = /** @type {ViewModule} */ (require("./view"))

const PANEL_ID = "fleet"
const COMMAND_ID = "open"
const DIALOG_ID = "board"
const TASK_DIALOG_ID = "task"
const TEXT_DIALOG_ID = "text"

// Host alerts cannot scroll their body, so text longer than this is shown in
// the plugin-owned text page instead.
const LONG_TEXT_LINES = 6
const LONG_TEXT_CHARS = 400

/**
 * @param {unknown} body
 * @returns {boolean}
 */
function isLongText(body) {
    if (typeof body !== "string") return false
    return body.length > LONG_TEXT_CHARS || body.split("\n").length > LONG_TEXT_LINES
}

/**
 * @param {HostResponse} response
 * @returns {HostResponse}
 */
function mapResponse(response) {
    return {
        ok: response.ok,
        status: response.status,
        json: response.json ?? null,
        text: response.text,
        error: response.error ?? "",
    }
}

/**
 * @param {HostContext} ctx
 * @param {unknown} ui
 * @param {TaskPort} task
 * @param {unknown} tokens
 * @returns {HostApi}
 */
function createPsychoscriptHost(ctx, ui, task, tokens) {
    const boardView = createView(tokens)
    const Server = /** @type {ServerService} */ (ctx.GetService("Server"))
    const Layout = /** @type {LayoutService} */ (ctx.GetService("Layout"))
    const Sessions = /** @type {SessionsService} */ (ctx.GetService("Sessions"))
    const Tabs = /** @type {TabsService} */ (ctx.GetService("Tabs"))
    const Dialog = /** @type {DialogService} */ (ctx.GetService("Dialog"))
    const Toast = /** @type {ToastService} */ (ctx.GetService("Toast"))
    const changed = ctx.CreateSignal()
    /** @type {Set<Timer>} */
    const activeTimers = new Set()
    let panelShown = false
    ctx.Disposing.Connect(() => {
        for (const timer of activeTimers) timer.clear()
    })

    // The plugin-owned dialog that is open (board popup or task detail), so a text
    // page that replaces it can restore it when the page closes.
    /** @type {OpenDialog | null} */
    let current = null
    /** @type {PendingText | null} */
    let pendingText = null

    /**
     * @param {string} id
     * @param {unknown} data
     */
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

    /**
     * @param {PendingText} pending
     */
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
        /**
         * @param {PromptDialogOptions} options
         * @returns {Promise<string | null | undefined>}
         */
        prompt(options) {
            return Dialog.PromptAsync({
                title: options.title,
                placeholder: options.placeholder,
                initial: options.initial,
            })
        },
        /**
         * @param {SelectDialogOptions} options
         * @returns {Promise<string | null | undefined>}
         */
        select(options) {
            return Dialog.SelectAsync({
                title: options.title,
                options: options.options,
                value: options.value,
            })
        },
        /**
         * @param {ConfirmDialogOptions} options
         * @returns {Promise<boolean>}
         */
        confirm(options) {
            return Dialog.ConfirmAsync({
                title: options.title,
                body: options.body,
                confirmLabel: options.confirmLabel,
                destructive: options.destructive,
            })
        },
        /**
         * @param {AlertDialogOptions} options
         * @returns {Promise<void>}
         */
        alert(options) {
            if (!isLongText(options.body)) return Dialog.AlertAsync({ title: options.title, body: options.body })
            return /** @type {Promise<void>} */ (
                new Promise((resolve) => {
                    const replaced = pendingText
                    pendingText = null
                    if (replaced) replaced.resolve()
                    pendingText = { resolve, previous: replaced ? replaced.previous : current }
                    Dialog.Open(TEXT_DIALOG_ID, { title: options.title, body: options.body })
                })
            )
        },
    }

    return {
        transport: {
            /**
             * @param {RpcRequest} request
             * @returns {Promise<HostResponse>}
             */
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
        /**
         * @param {() => unknown} callback
         */
        spawn(callback) {
            task.spawn(callback)
        },
        timers: {
            /**
             * @param {() => void} callback
             * @param {number} ms
             * @returns {Timer}
             */
            every(callback, ms) {
                let active = true
                /** @type {TaskHandle | null} */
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
                /** @type {Timer} */
                const timer = { clear }
                activeTimers.add(timer)
                schedule()
                return timer
            },
            /**
             * @param {() => void} callback
             * @param {number} ms
             * @returns {Timer}
             */
            once(callback, ms) {
                /** @type {TaskHandle | null} */
                let handle = null
                /** @type {Timer} */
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
        /**
         * @param {string} text
         * @param {NoticeVariant} [variant]
         */
        notify(text, variant) {
            // The Desktop toast contract supports only default, success, error,
            // and loading. Warning severity is represented by a default toast
            // with the app's warning icon so idle-tick and still-paused notices
            // keep their tone instead of being rejected by the host.
            switch (variant) {
                case "success":
                    Toast.Show({ title: text, variant: "success" })
                    return
                case "error":
                    Toast.Show({ title: text, variant: "error" })
                    return
                case "warning":
                    Toast.Show({ title: text, variant: "default", icon: "warning" })
                    return
                default:
                    Toast.Show({ title: text, variant: "default" })
            }
        },
        routedSession() {
            const routed = Sessions.Routed()
            return routed && routed.directory ? { id: routed.id, directory: routed.directory } : null
        },
        togglePanel() {
            panelShown = !panelShown
            Layout.TogglePanel(PANEL_ID, { transition: "default" })
        },
        /**
         * @param {OpenSessionData} data
         */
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
        /**
         * @param {OpenSessionData} data
         */
        openPopup(data) {
            panelShown = false
            openDialog(DIALOG_ID, { sessionId: data.sessionId, directory: data.directory })
        },
        closePopup() {
            closeDialog()
        },
        dialogDismissed,
        taskDialog: {
            /**
             * @param {OpenSessionData} data
             */
            open(data) {
                openDialog(TASK_DIALOG_ID, { sessionId: data.sessionId, directory: data.directory })
            },
            close() {
                closeDialog()
            },
        },
        textDialog,
        /**
         * @param {string} sessionId
         * @returns {{ narrow: boolean, hasShellTab: boolean }}
         */
        availability(sessionId) {
            const tabs = Tabs.List()
            const hasShellTab = Boolean(sessionId) && tabs.some((tab) => tab.sessionId === sessionId)
            return { narrow: Layout.Narrow(), hasShellTab }
        },
        /**
         * @param {string} sessionId
         */
        openSession(sessionId) {
            Tabs.Open({ sessionId, focus: true })
        },
        /**
         * @param {(session: RoutedSession | null) => void} listener
         */
        onRoutedChanged(listener) {
            Sessions.RoutedChanged.Connect(listener)
        },
        /**
         * @param {unknown} spec
         * @returns {unknown}
         */
        addPanel(spec) {
            return ctx.AddPanel(spec)
        },
        /**
         * @param {unknown} spec
         * @returns {unknown}
         */
        addCommand(spec) {
            return ctx.AddCommand(spec)
        },
        /**
         * @param {unknown} spec
         * @returns {unknown}
         */
        addDialog(spec) {
            return ctx.AddDialog(spec)
        },
        /**
         * @param {unknown} view
         * @param {unknown} model
         * @param {unknown} handlers
         * @returns {unknown}
         */
        renderBoard(view, model, handlers) {
            return boardView.renderBoard(ui, view, model, handlers)
        },
        /**
         * @param {unknown} view
         * @param {unknown} model
         * @param {unknown} handlers
         * @returns {unknown}
         */
        renderTaskDetail(view, model, handlers) {
            return boardView.renderTaskDetail(ui, view, model, handlers)
        },
        /**
         * @param {unknown} view
         * @param {unknown} data
         * @param {unknown} handlers
         * @returns {unknown}
         */
        renderTextDialog(view, data, handlers) {
            return boardView.renderTextDialog(ui, view, data, handlers)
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
