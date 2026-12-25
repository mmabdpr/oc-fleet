// Browser-side stand-in for the `@opencode/plugin/gui` host module, used only
// by the real-host harness to run the actual Solid board (src/gui.tsx) in a
// browser page. It shims exactly what the board imports: Plugin, Command,
// MenuItem, Panel, TitlebarItem, Ipc and the Context services it calls. Board
// RPC goes over HTTP to the deterministic board data port. It is test
// infrastructure and is never part of a production artifact.
import { createRoot, createSignal } from "solid-js"
import { insert } from "solid-js/web"

type Anything = any // eslint-disable-line @typescript-eslint/no-explicit-any

export const Plugin = { define: <T,>(definition: T): T => definition }
export const Ipc = { define: <T,>(definition: T): T => definition }
export const Command = { kind: "Command" }
export const MenuItem = { kind: "MenuItem" }
export const Panel = { kind: "Panel" }
export const TitlebarItem = { kind: "TitlebarItem" }

function element(tag: string, key: string, style = ""): HTMLElement {
    const node = document.createElement(tag)
    node.dataset.key = key
    if (style) node.setAttribute("style", style)
    return node
}

function Button(props: Anything): HTMLElement {
    const node = document.createElement("button")
    if (props["data-key"]) node.dataset.key = props["data-key"]
    node.addEventListener("click", (event) => props.onClick?.(event))
    insert(node, () => props.children)
    return node
}

function Dialog(props: Anything): HTMLElement {
    const node = element("section", "host-dialog-board")
    const title = document.createElement("h2")
    title.textContent = props.title ?? ""
    node.append(title)
    const body = document.createElement("div")
    insert(body, () => props.children)
    node.append(body)
    const footer = document.createElement("div")
    insert(footer, () => props.footer)
    node.append(footer)
    return node
}

/** Runs the Solid board plugin against the browser host stand-in and mounts it. */
export function mountBoard(plugin: Anything): void {
    const params = new URLSearchParams(location.search)
    const mode = params.get("mode") || "sidebar"
    const directory = params.get("directory") || "/workspace"
    const width = Number(params.get("width")) > 0 ? Number(params.get("width")) : 623
    const host = document.getElementById("host") as HTMLElement
    const session = { id: "ses_main", directory, server: { id: "sidecar" }, location: { directory } }
    const provided = new Map<unknown, unknown>()
    const added: Array<{ token: unknown; spec: Anything }> = []
    const strings: Record<string, string> = plugin.i18n.en
    const mountNode = (node: Node) => host.append(node)
    const render = (build: () => Node, parent: HTMLElement) => createRoot(() => parent.append(build()))
    const ctx: Anything = {
        id: "oc-fleet",
        t: (key: string) => strings[key] ?? key,
        provide: (token: unknown, impl: unknown) => provided.set(token, impl),
        main: (token: unknown) => provided.get(token),
        add: (token: unknown, factory: () => Anything) => added.push({ token, spec: factory() }),
        serverEndpoints: { get: () => ({ url: location.origin, headers: {} }) },
        sessions: { current: () => session, list: () => [session] },
        storage: {
            store: (_name: string, options: { initial: unknown }) => {
                const [value, set] = createSignal<Anything>(options.initial)
                return {
                    get value() {
                        return value()
                    },
                    ready: () => true,
                    set: (next: unknown) => set(next),
                    update: (change: (draft: Anything) => void) => {
                        const draft = structuredClone(value())
                        change(draft)
                        set(draft)
                    },
                }
            },
        },
        layout: {
            narrow: () => mode !== "sidebar",
            stored: () => [] as string[],
            close: () => undefined,
            side: { opened: () => true, toggle: () => undefined },
            open: () => {
                const panel = added.find((entry) => entry.token === Panel)?.spec
                const frame = element("div", "host-panel", `width:${width}px`)
                frame.dataset.width = String(width)
                createRoot(() => frame.append(panel.render({ session })))
                mountNode(frame)
            },
        },
        tabs: { list: () => (mode === "sidebar" ? [{ session }] : []), open: () => undefined },
        dialogs: {
            open: (build: (dialog: { close(): void }) => Node) => {
                const holder = element("div", "host-dialog")
                const dialog = { close: () => holder.remove() }
                render(() => build(dialog), holder)
                mountNode(holder)
                return dialog
            },
            alert: async () => undefined,
            prompt: async () => undefined,
            select: async () => undefined,
            confirm: async () => false,
        },
        toast: { show: () => undefined },
        ui: { Button, Dialog },
    }
    // The real-browser host waits for this signal before a navigation counts as loaded.
    const signalReady = (error: string) => {
        host.dataset.solidBoardReady = "true"
        ;(globalThis as Anything).__fleetHost = { ready: true, error }
    }
    try {
        plugin.main(ctx)
        plugin.setup(ctx)
        const open = added.find((entry) => entry.token === Command && entry.spec.id === "open")?.spec
        void Promise.resolve()
            .then(() => open.run())
            .then(
                () => signalReady(""),
                (error: unknown) => signalReady(String(error)),
            )
    } catch (error) {
        signalReady(String(error))
    }
}
