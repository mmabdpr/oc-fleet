/* global fetch, URLSearchParams, console, document */
// Owned browser-side Psychoscript host adapter. It loads the package's
// resolved GUI modules and manifest entry, renders their @opencode/ui nodes to
// DOM, and exposes host services backed by the deterministic RPC port.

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
    const routedDirectory = params.get("directory") || "/workspace"
    const panelWidth = Number(params.get("width")) > 0 ? Number(params.get("width")) : 623
    const panelHeight = Number(params.get("height")) > 0 ? Number(params.get("height")) : 800
    const promptAnswer = params.get("prompt") || ""
    const root = document.getElementById("host")
    const placementParam = params.get("placement") === "mobile" ? "mobile" : "side"
    const fixtureState = params.get("state") || "populated"
    const loopMode = params.get("loop") || ""
    const layoutMode = params.get("layout") || ""
    const brokenLayout = layoutMode === "broken"
    const stackedLayout = layoutMode === "stacked"
    const detailMode = params.get("detail") === "inline" ? "inline" : "overlay"
    const legacyDesign = params.get("design") === "legacy"
    const state = {
        panelOpen: false,
        panelPlacement: placementParam,
        panelSessionId: "",
        panelDirectory: routedDirectory,
        dialog: null,
        select: null,
        prompt: null,
        confirm: null,
        alert: null,
        toast: null,
        narrow: mode === "popup",
        tabs: mode === "popup" ? [] : [{ sessionId: "ses_main" }],
        routedSession: mode === "no-session" ? null : { id: "ses_main", directory: routedDirectory },
        routedChanged: null,
    }
    let version = 0
    let panelSpec = null
    const dialogSpecs = new Map()
    const commands = []
    const disposingListeners = []
    const scheduledDelays = []

    // Report only timers that are still scheduled. Completed request deadlines
    // clear themselves, so the panel keeps exactly its recurring background
    // delay instead of leaking one deadline per RPC call.
    const activeDelays = () =>
        scheduledDelays
            .filter((record) => record.active)
            .map((record) => record.seconds)
            .join(",")

    function fixtureLoopReply() {
        if (loopMode === "orchestrator-open") {
            return { paused: false, running: true, ticks: 0, session: "ses_loop", parent: "ses_orchestrator" }
        }
        if (loopMode === "orchestrator-return") {
            return { paused: false, running: true, ticks: 0, session: "ses_main", parent: "ses_orchestrator" }
        }
        return { paused: false, running: false, ticks: 0 }
    }

    function applyLayoutProps(el, props) {
        if (!props) return
        if (props.w !== undefined) el.dataset.w = String(props.w)
        if (props.pad !== undefined) el.dataset.pad = String(props.pad)
        if (props.gap !== undefined) el.dataset.gap = String(props.gap)
        if (props.wrap !== undefined) el.dataset.wrap = String(props.wrap)
        if (props.disabled !== undefined) el.dataset.disabled = String(Boolean(props.disabled))
    }

    const TEXT_COLORS = {
        "text-base": "#e6e6e6",
        "text-weak": "#9aa0a6",
        "status-danger": "#f87171",
        "status-info": "#4da3ff",
        "status-success": "#98c379",
    }

    function styleWidth(value) {
        if (value === "full") return "100%"
        if (typeof value === "number" && Number.isFinite(value)) return `${value}px`
        if (typeof value === "string" && /^\d+(?:\.\d+)?%$/.test(value)) return value
        return undefined
    }

    function applyLayout(el, props, kind) {
        const p = props || {}
        const s = el.style
        s.boxSizing = "border-box"
        s.minWidth = typeof p.minW === "number" ? `${p.minW}px` : "auto"
        if (typeof p.minH === "number") s.minHeight = `${p.minH}px`
        s.flexShrink = p.shrink ? "1" : "0"
        const width = styleWidth(p.w)
        if (width !== undefined) s.width = width
        if (typeof p.grow === "number") s.flexGrow = String(p.grow)
        if (p.h === "full") s.height = "100%"
        else if (typeof p.h === "number" && Number.isFinite(p.h)) s.height = `${p.h}px`
        if (kind === "row" || kind === "col") {
            s.display = "flex"
            s.flexDirection = kind === "row" ? "row" : "column"
            if (typeof p.gap === "number") s.gap = `${p.gap}px`
            if (typeof p.pad === "number") s.padding = `${p.pad}px`
            if (p.border) s.border = "1px solid #444"
            if (typeof p.radius === "number") s.borderRadius = `${p.radius}px`
            if (p.clip) s.overflow = "hidden"
            if (p.scrollY) s.overflowY = "auto"
            if (p.focusable) el.tabIndex = 0
            if (p.scrollX) s.overflowX = "auto"
            if (p.wrap) s.flexWrap = "wrap"
            if (typeof p.align === "string") {
                s.alignItems =
                    p.align === "center"
                        ? "center"
                        : p.align === "start"
                          ? "flex-start"
                          : p.align === "end"
                            ? "flex-end"
                            : p.align
            }
        }
        if (kind === "text") {
            s.whiteSpace = p.wrap ? "normal" : "nowrap"
            s.overflowWrap = p.wrap ? "anywhere" : "normal"
            s.fontSize = `${typeof p.size === "number" ? p.size : 12}px`
            s.fontWeight = p.weight ? String(p.weight) : "400"
            s.color = TEXT_COLORS[p.color] || p.color || "#d0d0d0"
            if (typeof p.textAlign === "string") s.textAlign = p.textAlign
        }
        if (kind === "button") {
            s.fontSize = p.size === "small" ? "12px" : "13px"
            s.padding = "4px 8px"
            s.border = "1px solid #555"
            s.borderRadius = "4px"
            s.background = p.variant === "ghost" ? "transparent" : "#24364a"
            s.color = "#e6e6e6"
            s.fontFamily = "inherit"
            if (p.pressed) s.background = "#2b4a6f"
            if (p.loading) s.opacity = "0.65"
        }
    }

    function makeNode(tag, props, children, kind) {
        const el = document.createElement(tag)
        if (props && props.key) el.dataset.key = props.key
        if (props && props.role) el.dataset.role = props.role
        applyLayoutProps(el, props)
        applyLayout(el, props, kind)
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
            el.onclick = (event) => {
                event.stopPropagation()
                try {
                    const result = props.onPress()
                    if (result && typeof result.catch === "function") result.catch(recordError)
                } catch (err) {
                    recordError(err)
                }
            }
        }
        return el
    }

    // Patch keyed nodes in place across renders so refreshes keep the same
    // control attached between a pointer press and release.
    function sameNodeShape(current, next) {
        if (current.nodeType !== next.nodeType) return false
        if (current.nodeType !== 1) return true
        if (current.tagName !== next.tagName) return false
        const currentKey = current.dataset.key
        const nextKey = next.dataset.key
        if (currentKey !== undefined || nextKey !== undefined) return currentKey === nextKey
        return true
    }

    function patchNode(current, next) {
        if (current.nodeType === 3) {
            if (current.nodeValue !== next.nodeValue) current.nodeValue = next.nodeValue
            return current
        }
        if (current.nodeType !== 1 || next.nodeType !== 1) return next
        if (current.tagName !== next.tagName) return next
        for (const attribute of Array.from(current.attributes)) {
            if (!next.hasAttribute(attribute.name)) current.removeAttribute(attribute.name)
        }
        for (const attribute of Array.from(next.attributes)) {
            if (attribute.name === "style") continue
            if (current.getAttribute(attribute.name) !== attribute.value) {
                current.setAttribute(attribute.name, attribute.value)
            }
        }
        current.style.cssText = next.style.cssText
        current.onclick = next.onclick || null
        current.oninput = next.oninput || null
        if (current.tagName === "INPUT" && "value" in next && current.value !== next.value) {
            current.value = next.value
        }
        patchChildren(current, next)
        return current
    }

    function patchChildren(currentParent, nextParent) {
        const currentChildren = Array.from(currentParent.childNodes)
        const nextChildren = Array.from(nextParent.childNodes)
        const keyed = new Map()
        for (const child of currentChildren) {
            if (child.nodeType === 1 && child.dataset.key !== undefined && !keyed.has(child.dataset.key)) {
                keyed.set(child.dataset.key, child)
            }
        }
        const used = new Set()
        let unkeyedIndex = 0
        const resolved = nextChildren.map((nextChild) => {
            const nextKey = nextChild.nodeType === 1 ? nextChild.dataset.key : undefined
            let candidate
            if (nextKey !== undefined) {
                candidate = keyed.get(nextKey)
            } else {
                while (unkeyedIndex < currentChildren.length) {
                    const child = currentChildren[unkeyedIndex]
                    unkeyedIndex += 1
                    if (used.has(child)) continue
                    if (child.nodeType === 1 && child.dataset.key !== undefined) continue
                    if (sameNodeShape(child, nextChild)) {
                        candidate = child
                        break
                    }
                }
            }
            if (candidate && !used.has(candidate) && sameNodeShape(candidate, nextChild)) {
                used.add(candidate)
                return patchNode(candidate, nextChild)
            }
            return nextChild
        })
        for (const child of currentChildren) {
            if (!used.has(child)) child.remove()
        }
        for (let index = 0; index < resolved.length; index += 1) {
            const existing = currentParent.childNodes[index]
            if (existing !== resolved[index]) {
                currentParent.insertBefore(resolved[index], existing || null)
            }
        }
    }

    const ui = {
        text(content, props) {
            return makeNode("span", { ...(props || {}), role: "text" }, [String(content ?? "")], "text")
        },
        row(props, children) {
            return makeNode("div", { ...(props || {}), role: "row" }, children, "row")
        },
        col(props, children) {
            return makeNode("div", { ...(props || {}), role: "col" }, children, "col")
        },
        button(props) {
            const el = makeNode(
                "button",
                { ...(props || {}), role: "button" },
                [String(props && props.text ? props.text : "")],
                "button",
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
            Promise.resolve().then(callback).catch(recordError)
            return { cancel() {} }
        },
        delay(seconds, callback) {
            const record = { seconds, active: true }
            scheduledDelays.push(record)
            let cancelled = false
            const id = globalThis.setTimeout(() => {
                record.active = false
                if (!cancelled) callback()
            }, seconds * 1000)
            return {
                cancel() {
                    cancelled = true
                    record.active = false
                    globalThis.clearTimeout(id)
                },
            }
        },
        cancel(handle) {
            if (handle && typeof handle.cancel === "function") handle.cancel()
        },
    }

    const manifestRes = await fetch("/plugin/modules.json")
    if (!manifestRes.ok) throw new Error(`cannot load plugin module manifest: ${manifestRes.status}`)
    const moduleManifest = await manifestRes.json()
    if (
        !moduleManifest ||
        !moduleManifest.entry ||
        typeof moduleManifest.entry.name !== "string" ||
        typeof moduleManifest.entry.url !== "string" ||
        !Array.isArray(moduleManifest.modules)
    ) {
        throw new Error("invalid plugin module manifest")
    }
    const sources = new Map()
    const moduleUrls = new Map()
    await Promise.all(
        moduleManifest.modules.map(async (entry) => {
            if (!entry || typeof entry.name !== "string" || typeof entry.url !== "string") {
                throw new Error("invalid plugin module entry")
            }
            const res = await fetch(entry.url)
            if (!res.ok) throw new Error(`cannot load plugin module ${entry.name}: ${res.status}`)
            sources.set(entry.name, await res.text())
            moduleUrls.set(entry.name, entry.url)
        }),
    )
    if (!sources.has(moduleManifest.entry.name) || moduleUrls.get(moduleManifest.entry.name) !== moduleManifest.entry.url) {
        throw new Error(`plugin module manifest does not expose the entry ${moduleManifest.entry.name}`)
    }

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

    function panelProps() {
        return {
            sessionId: state.panelSessionId,
            directory: state.panelDirectory,
            active: true,
            placement: state.panelPlacement,
            width: panelWidth,
            height: panelHeight,
        }
    }

    function openPanel(placement, sessionId) {
        state.panelOpen = true
        state.panelPlacement = placementParam === "mobile" ? "mobile" : placement || "side"
        const routed = state.routedSession
        state.panelSessionId = sessionId || (routed && routed.id) || "ses_main"
        state.panelDirectory = (routed && routed.directory) || "/workspace"
        if (panelSpec && typeof panelSpec.onFocus === "function") panelSpec.onFocus(panelProps())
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
            button.onclick = (event) => {
                event.stopPropagation()
                try {
                    const result = command.run()
                    if (result && typeof result.catch === "function") result.catch(recordError)
                } catch (err) {
                    recordError(err)
                }
            }
            palette.appendChild(button)
        }
        shell.appendChild(palette)
        const dialogSpec = state.dialog ? dialogSpecs.get(state.dialog.id) : null
        const inlineTaskDetail =
            detailMode === "inline" && state.dialog && state.dialog.id === "task" && Boolean(dialogSpec)
        if (state.panelOpen && panelSpec) {
            const hostPanel = document.createElement("div")
            hostPanel.dataset.key = "host-panel"
            hostPanel.dataset.placement = state.panelPlacement
            hostPanel.dataset.width = String(panelWidth)
            hostPanel.style.width = `${panelWidth}px`
            hostPanel.style.boxSizing = "border-box"
            hostPanel.style.padding = "0"
            hostPanel.style.border = "0"
            const node = panelSpec.render(view, panelProps())
            if (node) hostPanel.appendChild(node)
            if (inlineTaskDetail && dialogSpec) {
                const inlineDetail = dialogSpec.render(view, { data: state.dialog.data || {} })
                if (inlineDetail) hostPanel.appendChild(inlineDetail)
            }
            hostPanel.dataset.delays = activeDelays()
            shell.appendChild(hostPanel)
        }
        if (state.dialog && dialogSpec && !inlineTaskDetail) {
            if (state.dialog.id === "task" || state.dialog.id === "text") {
                const overlay = document.createElement("div")
                overlay.dataset.key = `host-dialog-${state.dialog.id}`
                overlay.dataset.role = "dialog"
                overlay.style.position = "fixed"
                overlay.style.inset = "0"
                overlay.style.display = "flex"
                overlay.style.alignItems = "center"
                overlay.style.justifyContent = "center"
                overlay.style.padding = "24px"
                overlay.style.background = "rgba(0, 0, 0, 0.58)"
                overlay.style.zIndex = "15"
                const frame = document.createElement("div")
                frame.dataset.key = `host-dialog-${state.dialog.id}-frame`
                frame.style.width = "820px"
                frame.style.maxWidth = "92vw"
                // Host large dialogs are a fixed-height frame that neither scrolls nor
                // grows: a page must scroll itself or its content is clipped.
                frame.style.height = "86vh"
                frame.style.display = "flex"
                frame.style.flexDirection = "column"
                frame.style.overflow = "hidden"
                frame.style.background = "#141414"
                frame.style.border = "1px solid #3a3a3a"
                frame.style.borderRadius = "10px"
                frame.style.padding = "16px"
                frame.style.boxSizing = "border-box"
                const node = dialogSpec.render(view, { data: state.dialog.data || {} })
                if (node) frame.appendChild(node)
                frame.dataset.delays = activeDelays()
                overlay.appendChild(frame)
                shell.appendChild(overlay)
            } else {
                const hostDialog = document.createElement("div")
                hostDialog.dataset.key = `host-dialog-${state.dialog.id}`
                hostDialog.style.width = `${panelWidth}px`
                hostDialog.style.boxSizing = "border-box"
                hostDialog.style.padding = "0"
                hostDialog.style.border = "0"
                if (params.get("dialogFrame") === "fixed") {
                    // Host large dialogs are a fixed-height frame that neither scrolls nor grows.
                    hostDialog.style.height = "86vh"
                    hostDialog.style.display = "flex"
                    hostDialog.style.flexDirection = "column"
                    hostDialog.style.overflow = "hidden"
                }
                const node = dialogSpec.render(view, { data: state.dialog.data || {} })
                if (node) hostDialog.appendChild(node)
                hostDialog.dataset.delays = activeDelays()
                shell.appendChild(hostDialog)
            }
        }
        if (state.toast) {
            const toast = document.createElement("div")
            toast.dataset.key = "host-toast"
            toast.dataset.role = "status"
            toast.dataset.variant = state.toast.variant || ""
            const title = state.toast.title || ""
            const body = state.toast.body || ""
            toast.textContent = body ? `${title} ${body}` : title
            shell.appendChild(toast)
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
                button.onclick = (event) => {
                    event.stopPropagation()
                    const current = state.select
                    state.select = null
                    if (current) current.resolve(option.value)
                    render()
                }
                modal.appendChild(button)
            })
            shell.appendChild(modal)
        }
        if (state.prompt) {
            const modal = document.createElement("div")
            modal.dataset.key = "host-prompt-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-prompt-title"
            title.textContent = state.prompt.title || ""
            modal.appendChild(title)
            const input = document.createElement("input")
            input.type = "text"
            input.dataset.key = "host-prompt-input"
            input.placeholder = state.prompt.placeholder || ""
            input.value = state.prompt.value || ""
            input.oninput = (event) => {
                if (state.prompt) state.prompt.value = event.currentTarget.value
            }
            modal.appendChild(input)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-prompt-confirm"
            confirm.textContent = "Confirm"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const current = state.prompt
                const dialog = event.currentTarget.closest('[data-key="host-prompt-dialog"]')
                const promptInput = dialog ? dialog.querySelector('[data-key="host-prompt-input"]') : null
                const value = promptInput ? promptInput.value : ""
                state.prompt = null
                if (current) current.resolve(value)
                render()
            }
            modal.appendChild(confirm)
            const cancel = document.createElement("button")
            cancel.type = "button"
            cancel.dataset.key = "host-prompt-cancel"
            cancel.textContent = "Cancel"
            cancel.onclick = (event) => {
                event.stopPropagation()
                const current = state.prompt
                state.prompt = null
                if (current) current.resolve(null)
                render()
            }
            modal.appendChild(cancel)
            shell.appendChild(modal)
        }
        if (state.confirm) {
            const modal = document.createElement("div")
            modal.dataset.key = "host-confirm-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-confirm-title"
            title.textContent = state.confirm.title || ""
            modal.appendChild(title)
            const body = document.createElement("div")
            body.dataset.key = "host-confirm-body"
            body.textContent = state.confirm.body || ""
            modal.appendChild(body)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-confirm-confirm"
            confirm.textContent = state.confirm.confirmLabel || "Confirm"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const current = state.confirm
                state.confirm = null
                if (current) current.resolve(true)
                render()
            }
            modal.appendChild(confirm)
            const cancel = document.createElement("button")
            cancel.type = "button"
            cancel.dataset.key = "host-confirm-cancel"
            cancel.textContent = "Cancel"
            cancel.onclick = (event) => {
                event.stopPropagation()
                const current = state.confirm
                state.confirm = null
                if (current) current.resolve(false)
                render()
            }
            modal.appendChild(cancel)
            shell.appendChild(modal)
        }
        if (state.alert) {
            const modal = document.createElement("div")
            modal.dataset.key = "host-alert-dialog"
            modal.dataset.role = "dialog"
            const title = document.createElement("div")
            title.dataset.key = "host-alert-title"
            title.textContent = state.alert.title || ""
            modal.appendChild(title)
            const body = document.createElement("div")
            body.dataset.key = "host-alert-body"
            body.textContent = state.alert.body || ""
            modal.appendChild(body)
            const confirm = document.createElement("button")
            confirm.type = "button"
            confirm.dataset.key = "host-alert-confirm"
            confirm.textContent = "OK"
            confirm.onclick = (event) => {
                event.stopPropagation()
                const current = state.alert
                state.alert = null
                if (current) current.resolve()
                render()
            }
            modal.appendChild(confirm)
            shell.appendChild(modal)
        }
        if (brokenLayout) applyBrokenLayout(shell)
        if (stackedLayout) applyStackedLayout(shell)
        if (legacyDesign) applyLegacyDesign(shell)
        if (root.firstChild && sameNodeShape(root.firstChild, shell)) {
            patchNode(root.firstChild, shell)
        } else {
            root.replaceChildren(shell)
        }
    }

    function applyBrokenLayout(container) {
        const panel = container.querySelector('[data-key="fleet-panel"]')
        if (panel) panel.style.overflow = "visible"
        const columns = container.querySelector('[data-key="fleet-columns"]')
        if (columns) {
            columns.style.flexWrap = "nowrap"
            columns.style.overflow = "visible"
        }
        for (const el of container.querySelectorAll('[data-key^="fleet-column-"]')) {
            const key = el.dataset.key || ""
            if (/^fleet-column-[a-z]+$/.test(key)) {
                el.style.width = "400px"
                el.style.flexShrink = "0"
            }
        }
        for (const el of container.querySelectorAll('[data-key^="fleet-card-title-"]')) {
            el.style.whiteSpace = "nowrap"
            el.style.width = "500px"
        }
    }

    function applyStackedLayout(container) {
        const columns = container.querySelector('[data-key="fleet-columns"]')
        if (columns) {
            columns.style.width = "100%"
            columns.style.flexWrap = "wrap"
            columns.style.overflow = "visible"
        }
        for (const el of container.querySelectorAll('[data-key^="fleet-column-"]')) {
            const key = el.dataset.key || ""
            if (/^fleet-column-[a-z]+$/.test(key)) {
                el.style.width = "48%"
                el.style.minWidth = "0px"
                el.style.flexShrink = "1"
            }
        }
    }

    function applyLegacyDesign(container) {
        for (const el of container.querySelectorAll('[data-key^="fleet-card-badge-"]')) {
            el.style.border = "0"
            el.style.padding = "0"
            el.style.borderRadius = "0"
        }
        const metaPrefixes = [
            '[data-key^="fleet-card-size-"]',
            '[data-key^="fleet-card-risk-"]',
            '[data-key^="fleet-card-priority-"]',
        ]
        for (const prefix of metaPrefixes) {
            for (const el of container.querySelectorAll(prefix)) {
                el.style.fontSize = "11px"
            }
        }
        for (const el of container.querySelectorAll('[data-key^="fleet-card-risk-"]')) {
            el.style.color = "#e6e6e6"
        }
    }

    const services = {
        Server: {
            async RpcAsync(rpcId, method, input, options) {
                if (fixtureState === "loading") return new Promise(() => {})
                if (fixtureState === "error") {
                    return { ok: false, status: 503, json: { error: "board unavailable" }, text: "", error: "" }
                }
                if (fixtureState === "timeout") {
                    // The real host reports its request deadline as a bare
                    // "timeout"; the panel must translate it into next steps.
                    return { ok: false, status: 500, json: { error: "timeout" }, text: "", error: "" }
                }
                const output = (value) => ({ ok: true, status: 200, json: { output: value }, text: "", error: "" })
                if (method === "loop" && loopMode) return output(fixtureLoopReply())
                if (fixtureState === "missing") {
                    if (method === "ensure") {
                        return output({
                            ok: true,
                            root: routedDirectory,
                            initialized: Boolean(globalThis.__fleetMissingReady),
                            version: "0.8.23",
                            protocol: 12,
                            restarted: false,
                        })
                    }
                }
                const directory = options && typeof options.directory === "string" ? options.directory : ""
                const query = directory ? `?location%5Bdirectory%5D=${encodeURIComponent(directory)}` : ""
                const res = await fetch(`/api/rpc/${encodeURIComponent(rpcId)}/${encodeURIComponent(method)}${query}`, {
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
                if (id !== "task" && id !== "text") state.panelOpen = false
                state.dialog = { id, data: data || {} }
                render()
            },
            Close() {
                state.dialog = null
                render()
            },
            PromptAsync(options) {
                if (params.has("prompt")) return Promise.resolve(promptAnswer)
                return new Promise((resolve) => {
                    state.prompt = {
                        title: options && options.title,
                        placeholder: options && options.placeholder,
                        value: options && typeof options.initial === "string" ? options.initial : "",
                        resolve,
                    }
                    render()
                })
            },
            ConfirmAsync(options) {
                return new Promise((resolve) => {
                    state.confirm = {
                        title: options && options.title,
                        body: options && options.body,
                        confirmLabel: options && options.confirmLabel,
                        resolve,
                    }
                    render()
                })
            },
            AlertAsync(options) {
                return new Promise((resolve) => {
                    state.alert = {
                        title: options && options.title,
                        body: options && options.body,
                        resolve,
                    }
                    render()
                })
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
                render()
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
        Disposing: {
            Connect(listener) {
                disposingListeners.push(listener)
                return { Disconnect() {} }
            },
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
            dialogSpecs.set(spec.id, spec)
            return {}
        },
    }

    try {
        const half = load(moduleManifest.entry.name)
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
            dialogId: dialogSpecs.has("board") ? "board" : undefined,
            dialog: services.Dialog,
            layout: services.Layout,
            toast: services.Toast,
            version: () => version,
            dismissDialog() {
                const id = state.dialog ? state.dialog.id : null
                const spec = id ? dialogSpecs.get(id) : null
                state.dialog = null
                if (spec && typeof spec.onDismiss === "function") spec.onDismiss()
                render()
                return id
            },
            dispose(reason) {
                for (const listener of disposingListeners) listener(reason || "reload")
            },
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
