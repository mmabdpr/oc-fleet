/* global fetch, URLSearchParams, console, document */
// Owned browser-side Psychoscript host adapter. It loads and executes the
// actual packaged plugin/gui modules, renders their @opencode/ui nodes to DOM,
// and exposes host services backed by the deterministic RPC port.

;(async function boot() {
    globalThis.__fleetHost = { ready: false, error: "" }
    function recordError(err) {
        const text = err && err.stack ? err.stack : String(err)
        if (globalThis.__fleetHost) globalThis.__fleetHost.error = text
        console.error(err)
    }
    globalThis.addEventListener("error", (event) => recordError(event.error || event.message))
    globalThis.addEventListener("unhandledrejection", (event) => recordError(event.reason))
    const params = new URLSearchParams(globalThis.location.search)
    const mode = params.get("mode") || "side"
    const root = document.getElementById("host")
    const state = {
        panelOpen: false,
        panelPlacement: "side",
        panelSessionId: "",
        panelDirectory: "/workspace",
        dialog: null,
        select: null,
        toast: null,
        narrow: mode === "popup",
        tabs: mode === "popup" ? [] : [{ sessionId: "ses_main" }],
        routedSession: mode === "no-session" ? null : { id: "ses_main", directory: "/workspace" },
        routedChanged: null,
    }
    let version = 0
    let panelSpec = null
    let dialogSpec = null
    const commands = []

    function makeNode(tag, props, children) {
        const el = document.createElement(tag)
        if (props && props.key) el.dataset.key = props.key
        if (props && props.role) el.dataset.role = props.role
        for (const child of children || []) {
            if (child === null || child === undefined || child === false) continue
            if (Array.isArray(child)) {
                for (const nested of child) if (nested) el.appendChild(nested)
            } else if (typeof child === "string") {
                el.appendChild(document.createTextNode(child))
            } else {
                el.appendChild(child)
            }
        }
        if (props && typeof props.onPress === "function") {
            el.addEventListener("click", (event) => {
                event.stopPropagation()
                try {
                    const result = props.onPress()
                    if (result && typeof result.catch === "function") result.catch(recordError)
                } catch (err) {
                    recordError(err)
                }
            })
        }
        return el
    }

    const ui = {
        text(content, props) {
            const el = makeNode("span", { key: props && props.key, role: "text" }, [String(content ?? "")])
            return el
        },
        row(props, children) {
            return makeNode("div", { key: props && props.key, role: "row", onPress: props && props.onPress }, children)
        },
        col(props, children) {
            return makeNode("div", { key: props && props.key, role: "col", onPress: props && props.onPress }, children)
        },
        button(props) {
            const el = makeNode(
                "button",
                { key: props && props.key, role: "button", onPress: props && props.onPress },
                [String(props && props.text ? props.text : "")],
            )
            el.type = "button"
            if (props && props.disabled) el.disabled = true
            if (props && props.pressed !== undefined) el.setAttribute("aria-pressed", String(props.pressed))
            return el
        },
    }

    const view = {
        Handler(callback) {
            return callback
        },
        Memo(_name, _version, render) {
            return render()
        },
    }

    const pluginModule = {
        contract: "1.21",
        defineWindow(setup) {
            return { setup }
        },
    }

    const task = {
        spawn(callback) {
            Promise.resolve()
                .then(callback)
                .catch(recordError)
        },
    }

    const sources = new Map()
    const names = ["init.js", "bridge.js", "board-controller.js", "board-model.js", "host.js", "shell.js", "view.js"]
    await Promise.all(
        names.map(async (name) => {
            const res = await fetch(`/plugin/${name}`)
            if (!res.ok) throw new Error(`cannot load plugin module ${name}: ${res.status}`)
            sources.set(name, await res.text())
        }),
    )

    const cache = new Map()
    function load(name) {
        const file = name.endsWith(".js") ? name : `${name}.js`
        if (cache.has(file)) return cache.get(file).exports
        const source = sources.get(file)
        if (source === undefined) throw new Error(`missing plugin module ${file}`)
        const module = { exports: {} }
        cache.set(file, module)
        const localRequire = (specifier) => {
            if (specifier === "@opencode/plugin") return pluginModule
            if (specifier === "@opencode/ui") return ui
            if (specifier.startsWith("./")) return load(specifier.slice(2))
            throw new Error(`unexpected require(${specifier})`)
        }
        const fn = new Function("require", "module", "exports", "task", source)
        fn(localRequire, module, module.exports, task)
        return module.exports
    }

    function openPanel(placement, sessionId) {
        state.panelOpen = true
        state.panelPlacement = placement || "side"
        const routed = state.routedSession
        state.panelSessionId = sessionId || (routed && routed.id) || "ses_main"
        state.panelDirectory = (routed && routed.directory) || "/workspace"
        if (panelSpec && typeof panelSpec.onFocus === "function") {
            panelSpec.onFocus({
                sessionId: state.panelSessionId,
                directory: state.panelDirectory,
                placement: state.panelPlacement,
            })
        }
        render()
    }

    function closePanel() {
        state.panelOpen = false
        render()
    }

    function render() {
        const shell = document.createElement("div")
        shell.dataset.key = "host-shell"
        const palette = document.createElement("div")
        palette.dataset.key = "host-commands"
        for (const command of commands) {
            const button = document.createElement("button")
            button.type = "button"
            button.dataset.key = `host-command-${command.id}`
            button.dataset.role = "button"
            button.textContent = command.title
            button.addEventListener("click", (event) => {
                event.stopPropagation()
                try {
                    const result = command.run()
                    if (result && typeof result.catch === "function") result.catch(recordError)
                } catch (err) {
                    recordError(err)
                }
            })
            palette.appendChild(button)
        }
        shell.appendChild(palette)
        if (state.panelOpen && panelSpec) {
            const hostPanel = document.createElement("div")
            hostPanel.dataset.key = "host-panel"
            hostPanel.dataset.placement = state.panelPlacement
            const node = panelSpec.render(
                view,
                {
                    sessionId: state.panelSessionId,
                    directory: state.panelDirectory,
                    placement: state.panelPlacement,
                },
                state.panelPlacement,
            )
            if (node) hostPanel.appendChild(node)
            shell.appendChild(hostPanel)
        }
        if (state.dialog && dialogSpec && state.dialog.id === dialogSpec.id) {
            const hostDialog = document.createElement("div")
            hostDialog.dataset.key = `host-dialog-${state.dialog.id}`
            const node = dialogSpec.render(view, { data: state.dialog.data || {} })
            if (node) hostDialog.appendChild(node)
            shell.appendChild(hostDialog)
        }
        if (state.select) {
            const modal = document.createElement("div")
            modal.dataset.key = "host-select-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-select-title"
            title.textContent = state.select.title || ""
            modal.appendChild(title)
            state.select.options.forEach((option, index) => {
                const button = document.createElement("button")
                button.type = "button"
                button.dataset.key = `host-select-option-${index}`
                button.dataset.value = String(option.value)
                button.textContent = option.label
                button.addEventListener("click", (event) => {
                    event.stopPropagation()
                    const current = state.select
                    state.select = null
                    if (current) current.resolve(option.value)
                    render()
                })
                modal.appendChild(button)
            })
            shell.appendChild(modal)
        }
        root.replaceChildren(shell)
    }

    const services = {
        Server: {
            async RpcAsync(rpcId, method, input) {
                const res = await fetch(`/api/rpc/${encodeURIComponent(rpcId)}/${encodeURIComponent(method)}`, {
                    method: "POST",
                    headers: { "content-type": "application/json" },
                    body: JSON.stringify({ input }),
                })
                const text = await res.text()
                const json = (() => {
                    try {
                        return JSON.parse(text)
                    } catch {
                        return null
                    }
                })()
                return { ok: res.ok, status: res.status, json, text, error: "" }
            },
        },
        Layout: {
            TogglePanel(id) {
                if (id !== "fleet") return
                if (state.panelOpen) closePanel()
                else openPanel("side")
            },
            OpenPanel(id, opts) {
                if (id !== "fleet") return
                state.dialog = null
                openPanel("side", opts && opts.sessionId)
            },
            Narrow() {
                return state.narrow
            },
        },
        Sessions: {
            Routed() {
                return state.routedSession
            },
            RoutedChanged: {
                Connect(listener) {
                    state.routedChanged = listener
                    return { Disconnect() {} }
                },
            },
        },
        Tabs: {
            List() {
                return state.tabs
            },
            Open(opts) {
                if (opts && opts.sessionId) state.tabs.push({ sessionId: opts.sessionId })
                render()
            },
        },
        Dialog: {
            Open(id, data) {
                state.dialog = { id, data: data || {} }
                render()
            },
            Close() {
                state.dialog = null
                render()
            },
            PromptAsync() {
                return Promise.resolve("")
            },
            ConfirmAsync() {
                return Promise.resolve(true)
            },
            AlertAsync() {
                return Promise.resolve()
            },
            SelectAsync(options) {
                return new Promise((resolve) => {
                    state.select = {
                        title: options && options.title,
                        options: (options && options.options) || [],
                        value: options && options.value,
                        resolve,
                    }
                    render()
                })
            },
        },
        Toast: {
            Show(options) {
                state.toast = options
            },
        },
    }

    const ctx = {
        CreateSignal() {
            return {
                Version() {
                    return version
                },
                Fire() {
                    version += 1
                    render()
                },
                Connect() {
                    return { Disconnect() {} }
                },
            }
        },
        GetService(name) {
            return services[name]
        },
        AddCommand(spec) {
            commands.push(spec)
            return {}
        },
        AddPanel(spec) {
            panelSpec = spec
            return {}
        },
        AddDialog(spec) {
            dialogSpec = spec
            return {}
        },
    }

    try {
        const half = load("init.js")
        half.setup(ctx)
        render()
        if (mode === "error") {
            globalThis.__fleetHost = { ready: true, error: "test host error" }
            return
        }
        globalThis.__fleetHost = {
            ready: true,
            error: "",
            state,
            commands: commands.map((command) => command.id),
            panelId: panelSpec && panelSpec.id,
            dialogId: dialogSpec && dialogSpec.id,
            version: () => version,
        }
    } catch (err) {
        recordError(err)
    }
})().catch((err) => {
    const root = document.getElementById("host")
    if (root) root.textContent = `host boot failed: ${err && err.message ? err.message : String(err)}`
    if (globalThis.__fleetHost) {
        globalThis.__fleetHost.ready = false
        globalThis.__fleetHost.error = String(err && err.stack ? err.stack : err)
    }
})
