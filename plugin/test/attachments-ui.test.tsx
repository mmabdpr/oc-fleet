import type { JSX } from "solid-js"
import { createComponent } from "solid-js"
import { render } from "solid-js/web"
import { PluginContextProvider } from "@opencode/plugin/tui"
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { fileURLToPath, URL as NodeURL } from "node:url"
import { afterEach, describe, expect, it, vi } from "vitest"
import { type AttachmentMetadata } from "../src/ui-model.ts"
import type { AttachmentPick } from "../src/ui-actions.ts"
import {
    Board,
    cancelOnWindowFocus,
    createBrowserAddAttachment,
    createBrowserAttachmentPicker,
    createBrowserFileInput,
    guiAttachmentFailure,
    guiAttachmentPorts,
    guiAttachmentReveal,
    TaskDetailPanel,
    type ShellContext,
} from "../src/gui.tsx"
import {
    DetailView,
    detachedRunner,
    localAttachmentReader,
    MAX_ATTACHMENT_BYTES,
    readLocalAttachment,
} from "../src/tui.tsx"
import type { BoardTask } from "../src/tui-types.ts"
import type { TaskDetail } from "../src/gui-controller.ts"

// Test kinds: the ports, picker, model, and command tests are state-based unit
// tests over injected narrow ports. The TaskDetailPanel and DetailView renders
// are collaboration tests between the JSX surface and those ports. The size pin
// is a cross-language contract test against the C# board rule. The local file
// read adapter is a thin external-boundary test; the child-process runner is a
// state-based unit test over its injected spawn port.

const attachment: AttachmentMetadata = {
    id: "A-0001",
    task_id: "T-0001",
    original_file_name: "diagram.png",
    display_name: "diagram.png",
    media_type: "image/png",
    byte_size: 2048,
    sha256: "abc123",
    created_at: "2026-01-02T00:00:00Z",
    storage_path: "attachments/T-0001/A-0001",
}

function guiTask(
    overrides: Partial<TaskDetail & { attachments?: AttachmentMetadata[]; attachment_count?: number }> = {},
) {
    return {
        id: "T-0001",
        title: "Alpha",
        status: "doing",
        touches: [],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 1,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    } satisfies TaskDetail & { attachments?: AttachmentMetadata[]; attachment_count?: number }
}

function makeTask(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Ship the board",
        status: "ready",
        touches: [],
        size: "S",
        risk: "standard",
        priority: 10,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

function FakeButton(props: { children?: unknown; onClick?: () => void; disabled?: boolean }) {
    const element = document.createElement("button")
    element.type = "button"
    element.disabled = Boolean(props.disabled)
    element.textContent = typeof props.children === "string" ? props.children : ""
    element.addEventListener("click", () => props.onClick?.())
    return element as unknown as JSX.Element
}

function FakeDialog() {
    return document.createElement("div") as unknown as JSX.Element
}

type ToastOptions = { title: string; description?: string; variant?: string }

function createShell() {
    const toasts: ToastOptions[] = []
    const dialogs = {
        alert: vi.fn(async (_options: { title: string; description: string }) => {}),
        confirm: vi.fn(async (_options: { title: string; description: string }) => true),
        prompt: vi.fn(async (_options: { title: string; description?: string }) => undefined as string | undefined),
        select: vi.fn(async (_options: { title: string }) => undefined as unknown),
    }
    const ctx = {
        t: (key: string) => key,
        main: () => {
            throw new Error("the detail panel does not use the bridge")
        },
        ui: { Button: FakeButton as never, Dialog: FakeDialog as never },
        dialogs,
        toast: {
            show: (options: ToastOptions) => {
                toasts.push(options)
            },
        },
        tabs: { open: vi.fn() },
    } as unknown as ShellContext
    return { ctx, dialogs, toasts }
}

function mount(element: () => JSX.Element) {
    const container = document.createElement("div")
    document.body.append(container)
    const dispose = render(element, container)
    return { container, dispose }
}

async function flush(rounds = 30) {
    for (let index = 0; index < rounds; index += 1) await Promise.resolve()
}

function button(container: HTMLElement, text: string): HTMLButtonElement {
    const found = [...container.querySelectorAll("button")].find((item) => item.textContent === text)
    if (!found) throw new Error(`button not found: ${text}`)
    return found
}

function hasButton(container: HTMLElement, text: string): boolean {
    return [...container.querySelectorAll("button")].some((item) => item.textContent === text)
}

function press(container: ParentNode, label: string) {
    const element = [...container.querySelectorAll("text")].find((node) => node.textContent?.includes(label))
    if (!element) throw new Error(`missing rendered text: ${label}\n${container.textContent ?? ""}`)
    element.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }))
    element.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, cancelable: true }))
}

/** Fixture that runs the detached runner and captures its child error listener. */
function detachedRunnerErrorListener(): ((error: Error) => void) | undefined {
    let listener: ((error: Error) => void) | undefined
    detachedRunner(() => ({
        on: (_event: "error", handler: (error: Error) => void) => {
            listener = handler
        },
        unref: () => {},
    }))("missing-opener", ["/repo/file.png"])
    return listener
}

function tuiContext() {
    return {
        theme: {
            text: {
                base: "#ffffff",
                muted: "#888888",
                feedback: { info: { base: "#00ffff" }, error: { base: "#ff0000" } },
            },
        },
        renderer: { width: 100, height: 30 },
    } as never
}

function mountDetail(
    task: BoardTask & { attachments?: AttachmentMetadata[]; attachment_count?: number },
    handler?: unknown,
) {
    return mount(() =>
        createComponent(PluginContextProvider, {
            value: tuiContext(),
            get children() {
                return createComponent(DetailView, {
                    task,
                    onOpen: () => {},
                    onAttachment: handler as never,
                })
            },
        }),
    )
}

function boardStatus() {
    return {
        root: "/repo",
        counts: { backlog: 0, ready: 1, doing: 0, review: 0, blocked: 0, done: 0, cancelled: 0, archived: 0 },
        wip: { doing: 0, max: 3, review: 0, load: 0, max_load: 4, mode: "auto" },
        needs_tick: false,
        reasons: [],
        in_flight: [],
        reviews_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
    }
}

function mountBoard() {
    const { ctx, dialogs } = createShell()
    const bridge = {
        call: vi.fn(async (input: { method: string; params?: Record<string, unknown> }) => {
            if (input.method === "ensure") return { result: { ok: true, initialized: true } }
            if (input.method === "board_tasks") return { result: [makeTask({ title: "Alpha" })] }
            if (input.method === "status") return { result: boardStatus() }
            if (input.method === "show") return { result: guiTask({ attachments: [attachment] }) }
            if (input.method === "open_attachment") return { result: { content_base64: "aGk=" } }
            return { result: {} }
        }),
        tick: vi.fn(),
        pause: vi.fn(),
        resume: vi.fn(),
        log: vi.fn(async () => ({ accepted: 0 })),
        loop: vi.fn(async () => ({ paused: false, running: false, ticks: 0 })),
        restartLoop: vi.fn(),
    }
    const shell = { ...ctx, main: () => bridge } as ShellContext
    const mounted = mount(() =>
        createComponent(Board, {
            ctx: shell,
            session: { directory: "/repo", id: "ses_current", server: { id: "srv_1" } } as never,
        }),
    )
    return { mounted, bridge, dialogs }
}

async function openBoardDetail(container: HTMLElement) {
    const card = [...container.querySelectorAll<HTMLElement>("div")].find(
        (element) => element.textContent?.includes("Alpha") && element.style.cursor === "pointer",
    )
    if (!card) throw new Error(`clickable card not found\n${container.textContent ?? ""}`)
    card.click()
    await flush()
}

afterEach(() => {
    document.body.innerHTML = ""
})

describe("GUI attachment ports", () => {
    it("adapts the call port", async () => {
        // Arrange
        const { ctx } = createShell()
        const call = vi.fn(async (_method: string, _params?: Record<string, unknown>) => ({ result: "ok" }))
        const ports = guiAttachmentPorts(ctx, "/repo", call)

        // Act
        const result = await ports.call("attachments", { id: "T-0001" })

        // Assert
        expect(result).toEqual({ result: "ok" })
        expect(call).toHaveBeenCalledWith("attachments", { id: "T-0001" })
    })

    it("adapts the alert dialog", async () => {
        // Arrange
        const { ctx, dialogs } = createShell()
        const ports = guiAttachmentPorts(ctx, "/repo", async () => ({ result: undefined }))

        // Act
        await ports.alert("Title", "Message")

        // Assert
        expect(dialogs.alert).toHaveBeenCalledWith({ title: "Title", description: "Message" })
    })

    it("adapts the confirm dialog", async () => {
        // Arrange
        const { ctx, dialogs } = createShell()
        const ports = guiAttachmentPorts(ctx, "/repo", async () => ({ result: undefined }))

        // Act
        await ports.confirm("Title", "Message")

        // Assert
        expect(dialogs.confirm).toHaveBeenCalledWith({ title: "Title", description: "Message" })
    })

    it("adapts prompt options", async () => {
        // Arrange
        const { ctx, dialogs } = createShell()
        const ports = guiAttachmentPorts(ctx, "/repo", async () => ({ result: undefined }))

        // Act
        await ports.prompt("Title", { description: "Desc", placeholder: "Path", value: "/repo" })

        // Assert
        expect(dialogs.prompt).toHaveBeenCalledWith({
            title: "Title",
            description: "Desc",
            placeholder: "Path",
            value: "/repo",
        })
    })

    it("adapts select options", async () => {
        // Arrange
        const { ctx, dialogs } = createShell()
        const ports = guiAttachmentPorts(ctx, "/repo", async () => ({ result: undefined }))
        const options = [{ value: "A-0001", title: "diagram.png" }]

        // Act
        await ports.select("Title", options)

        // Assert
        expect(dialogs.select).toHaveBeenCalledWith({ title: "Title", options, current: undefined })
    })

    it("adapts toasts", () => {
        // Arrange
        const { ctx, toasts } = createShell()
        const ports = guiAttachmentPorts(ctx, "/repo", async () => ({ result: undefined }))

        // Act
        ports.toast("Added", "success")

        // Assert
        expect(toasts).toEqual([{ title: "title", description: "Added", variant: "success" }])
    })

    it("reports an attachment failure through the shell", () => {
        // Arrange
        const { ctx, toasts } = createShell()
        const fail = guiAttachmentFailure(ctx)

        // Act
        fail(new Error("missing_file"))

        // Assert
        expect(toasts).toEqual([
            { title: "title", description: "Attachment add failed: missing_file", variant: "error" },
        ])
    })

    it("reveals an attachment through the desktop host", async () => {
        // Arrange
        const reveal = vi.fn(async (_path: string) => true)
        const toast = { show: vi.fn() }

        // Act
        await guiAttachmentReveal({ desktop: { reveal }, toast }, "/repo/")(attachment)

        // Assert
        expect(reveal).toHaveBeenCalledWith("/repo/attachments/T-0001/A-0001")
        expect(toast.show).not.toHaveBeenCalled()
    })

    it("shows the path when the desktop host is unavailable", async () => {
        // Arrange
        const toast = { show: vi.fn() }

        // Act
        await guiAttachmentReveal({ toast }, "/repo")(attachment)

        // Assert
        expect(toast.show).toHaveBeenCalledWith({
            title: "diagram.png",
            description: "/repo/attachments/T-0001/A-0001",
        })
    })
})

describe("GUI browser picker", () => {
    const tick = () => new Promise((resolve) => setTimeout(resolve, 0))

    it("creates a browser file input", () => {
        // Arrange
        const create = createBrowserFileInput

        // Act
        const element = create()

        // Assert
        expect(element.tagName).toBe("INPUT")
    })

    it("attaches the input to the document while picking", async () => {
        // Arrange
        const input = document.createElement("input")
        const pick = createBrowserAttachmentPicker(() => input)

        // Act
        const pending = pick()

        try {
            // Assert
            expect(document.body.contains(input)).toBe(true)
        } finally {
            input.dispatchEvent(new Event("cancel"))
            await pending
        }
    })

    it("removes the input after a selection settles", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })

        // Act
        input.dispatchEvent(new Event("change"))
        await pending

        // Assert
        expect(document.body.contains(input)).toBe(false)
    })

    it("removes the input after cancel settles", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()

        // Act
        input.dispatchEvent(new Event("cancel"))
        await pending

        // Assert
        expect(document.body.contains(input)).toBe(false)
    })

    it("settles once when cancel fires twice", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()

        // Act
        input.dispatchEvent(new Event("cancel"))
        input.dispatchEvent(new Event("cancel"))
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("settles through the fallback when cancel is unavailable", async () => {
        // Arrange
        const input = document.createElement("input")
        let cancel: (() => void) | undefined
        const pending = createBrowserAttachmentPicker(
            () => input,
            (notify) => {
                cancel = notify
                return () => {}
            },
        )()

        // Act
        cancel?.()
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("keeps a selected file when the fallback fires while reading", async () => {
        // Arrange
        const input = document.createElement("input")
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })
        let cancel: (() => void) | undefined
        const pending = createBrowserAttachmentPicker(
            () => input,
            (notify) => {
                cancel = notify
                return () => {}
            },
        )()
        input.dispatchEvent(new Event("change"))

        // Act
        cancel?.()
        const result = await pending

        // Assert
        expect(result?.file_name).toBe("diagram.png")
    })

    it("keeps a selected file when the fallback fires before the change event", async () => {
        // Arrange
        const input = document.createElement("input")
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })
        let cancel: (() => void) | undefined
        const pending = createBrowserAttachmentPicker(
            () => input,
            (notify) => {
                cancel = notify
                return () => {}
            },
        )()

        // Act
        cancel?.()
        input.dispatchEvent(new Event("change"))
        const result = await pending

        // Assert
        expect(result?.file_name).toBe("diagram.png")
    })

    it("settles through the fallback when the input exposes oncancel", async () => {
        // Arrange
        const input = document.createElement("input")
        Object.defineProperty(input, "oncancel", { value: null, configurable: true })
        let cancel: (() => void) | undefined
        const pending = createBrowserAttachmentPicker(
            () => input,
            (notify) => {
                cancel = notify
                return () => {}
            },
        )()

        // Act
        cancel?.()
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("stops the fallback when the input cancel event settles", async () => {
        // Arrange
        const input = document.createElement("input")
        const stop = vi.fn()
        const pending = createBrowserAttachmentPicker(
            () => input,
            () => stop,
        )()

        // Act
        input.dispatchEvent(new Event("cancel"))
        await pending

        // Assert
        expect(stop).toHaveBeenCalledOnce()
    })

    it("stops the fallback after a selection", async () => {
        // Arrange
        const input = document.createElement("input")
        const stop = vi.fn()
        const pending = createBrowserAttachmentPicker(
            () => input,
            () => stop,
        )()
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })

        // Act
        input.dispatchEvent(new Event("change"))
        await pending

        // Assert
        expect(stop).toHaveBeenCalledOnce()
    })

    it("stops a synchronous fallback after settling", async () => {
        // Arrange
        const input = document.createElement("input")
        const stop = vi.fn()
        const pending = createBrowserAttachmentPicker(
            () => input,
            (cancel) => {
                cancel()
                return stop
            },
        )()

        // Act
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
        expect(stop).toHaveBeenCalledOnce()
    })

    it("does not click the input after a synchronous fallback settles", async () => {
        // Arrange
        const input = document.createElement("input")
        const click = vi.spyOn(input, "click")
        const pending = createBrowserAttachmentPicker(
            () => input,
            (cancel) => {
                cancel()
                return () => {}
            },
        )()

        // Act
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
        expect(click).not.toHaveBeenCalled()
    })

    it("ignores a fallback cancel after settling", async () => {
        // Arrange
        const input = document.createElement("input")
        const remove = vi.spyOn(input, "remove")
        let cancel: (() => void) | undefined
        const pending = createBrowserAttachmentPicker(
            () => input,
            (notify) => {
                cancel = notify
                return () => {}
            },
        )()
        input.dispatchEvent(new Event("cancel"))
        await pending

        // Act
        cancel?.()

        // Assert
        expect(remove).toHaveBeenCalledOnce()
    })

    it("settles on window focus through the default fallback", async () => {
        // Arrange
        const pending = createBrowserAttachmentPicker(() => document.createElement("input"), undefined)()

        // Act
        window.dispatchEvent(new Event("focus"))
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("keeps a selected file when focus fires before the files are installed", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()
        window.dispatchEvent(new Event("focus"))
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })
        await tick()

        // Act
        input.dispatchEvent(new Event("change"))
        const result = await pending

        // Assert
        expect(result?.file_name).toBe("diagram.png")
    })

    it("cancels when the window regains focus", async () => {
        // Arrange
        const cancel = vi.fn()
        const stop = cancelOnWindowFocus(cancel)

        try {
            // Act
            window.dispatchEvent(new Event("focus"))
            await tick()

            // Assert
            expect(cancel).toHaveBeenCalledOnce()
        } finally {
            stop()
        }
    })

    it("stops listening after cleanup", async () => {
        // Arrange
        const cancel = vi.fn()
        const stop = cancelOnWindowFocus(cancel)

        // Act
        stop()
        window.dispatchEvent(new Event("focus"))
        await tick()

        // Assert
        expect(cancel).not.toHaveBeenCalled()
    })

    it("does not cancel a focus observed before cleanup", async () => {
        // Arrange
        const cancel = vi.fn()
        const stop = cancelOnWindowFocus(cancel)
        window.dispatchEvent(new Event("focus"))

        // Act
        stop()
        await tick()

        // Assert
        expect(cancel).not.toHaveBeenCalled()
    })

    it("reads the selected file", async () => {
        // Arrange
        const input = document.createElement("input")
        const pick = createBrowserAttachmentPicker(() => input)
        const pending = pick()
        Object.defineProperty(input, "files", {
            value: [{ name: "diagram.png", type: "image/png", arrayBuffer: async () => new Uint8Array([1]).buffer }],
            configurable: true,
        })

        // Act
        input.dispatchEvent(new Event("change"))
        const result = await pending

        // Assert
        expect(result?.file_name).toBe("diagram.png")
    })

    it("resolves undefined when cancelled", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()

        // Act
        input.dispatchEvent(new Event("cancel"))
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("rejects when the selected file cannot be read", async () => {
        // Arrange
        const input = document.createElement("input")
        const pending = createBrowserAttachmentPicker(() => input)()
        Object.defineProperty(input, "files", {
            value: [
                {
                    name: "diagram.png",
                    type: "image/png",
                    arrayBuffer: async () => {
                        throw new Error("missing_file")
                    },
                },
            ],
            configurable: true,
        })

        // Act
        input.dispatchEvent(new Event("change"))

        // Assert
        await expect(pending).rejects.toThrow("missing_file")
    })

    it("rejects when clicking the input throws", async () => {
        // Arrange
        const input = document.createElement("input")
        input.click = () => {
            throw new Error("click_blocked")
        }

        // Act
        const pending = createBrowserAttachmentPicker(() => input)()

        // Assert
        await expect(pending).rejects.toThrow("click_blocked")
    })

    it("removes the input when clicking the input throws", async () => {
        // Arrange
        const input = document.createElement("input")
        input.click = () => {
            throw new Error("click_blocked")
        }

        // Act
        const pending = createBrowserAttachmentPicker(() => input)()
        await pending.catch(() => {})

        // Assert
        expect(document.body.contains(input)).toBe(false)
    })

    it("stops the fallback when clicking the input throws", async () => {
        // Arrange
        const input = document.createElement("input")
        input.click = () => {
            throw new Error("click_blocked")
        }
        const stop = vi.fn()
        const pending = createBrowserAttachmentPicker(
            () => input,
            () => stop,
        )()

        // Act
        await pending.catch(() => {})

        // Assert
        expect(stop).toHaveBeenCalledOnce()
    })

    it("adds a picked file", async () => {
        // Arrange
        const pick = vi.fn(async () => ({ file_name: "a.txt", media_type: "text/plain", content: "aGk=" }))
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await createBrowserAddAttachment(pick, add)()

        // Assert
        expect(add).toHaveBeenCalledOnce()
    })

    it("skips the add when cancelled", async () => {
        // Arrange
        const pick = vi.fn(async () => undefined)
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await createBrowserAddAttachment(pick, add)()

        // Assert
        expect(add).not.toHaveBeenCalled()
    })

    it("reports a picker failure", async () => {
        // Arrange
        const pick = vi.fn(async () => {
            throw new Error("missing_file")
        })
        const fail = vi.fn()

        // Act
        await createBrowserAddAttachment(pick, async () => {}, fail)()

        // Assert
        expect(fail).toHaveBeenCalledWith(expect.objectContaining({ message: "missing_file" }))
    })

    it("settles a picker failure without a reporter", async () => {
        // Arrange
        const pick = vi.fn(async () => {
            throw new Error("missing_file")
        })

        // Act
        await createBrowserAddAttachment(pick, async () => {})()

        // Assert
        expect(pick).toHaveBeenCalledOnce()
    })
})

describe("GUI task detail", () => {
    function renderPanel(overrides: Record<string, unknown> = {}) {
        const { ctx } = createShell()
        return mount(() =>
            createComponent(TaskDetailPanel, {
                ctx,
                id: "T-0001",
                task: guiTask({ attachments: [attachment] }) as never,
                loading: false,
                error: null,
                onClose: () => {},
                onRefresh: () => {},
                onBack: () => {},
                canBack: false,
                trail: [],
                onTrail: () => {},
                childTasks: [],
                dependencyTasks: [],
                onActions: () => {},
                onOpenTask: () => {},
                ...overrides,
            }),
        )
    }

    it("renders attachment metadata and count", () => {
        // Arrange
        const mounted = renderPanel()

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""

            // Assert
            expect(rendered).toContain("Attachments (1)")
            expect(rendered).toContain("diagram.png")
            expect(rendered).toContain("image/png")
            expect(rendered).toContain("2.0 KiB")
            expect(rendered).toContain("attachments/T-0001/A-0001")
        } finally {
            mounted.dispose()
        }
    })

    it("shows the empty state with the fallback count", () => {
        // Arrange
        const mounted = renderPanel({ task: guiTask({ attachment_count: 2 }) })

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""

            // Assert
            expect(rendered).toContain("Attachments (2)")
            expect(rendered).toContain("No attachments.")
        } finally {
            mounted.dispose()
        }
    })

    it("invokes the add control", async () => {
        // Arrange
        const onAddAttachment = vi.fn(async () => {})
        const mounted = renderPanel({ onAddAttachment })

        try {
            // Act
            button(mounted.container, "Add attachment").click()
            await flush()

            // Assert
            expect(onAddAttachment).toHaveBeenCalledOnce()
        } finally {
            mounted.dispose()
        }
    })

    it("invokes the open control", async () => {
        // Arrange
        const onOpenAttachment = vi.fn(async (_item: AttachmentMetadata) => {})
        const mounted = renderPanel({ onOpenAttachment })

        try {
            // Act
            button(mounted.container, "Open").click()
            await flush()

            // Assert
            expect(onOpenAttachment).toHaveBeenCalledWith(attachment)
        } finally {
            mounted.dispose()
        }
    })

    it("invokes the remove control", async () => {
        // Arrange
        const onRemoveAttachment = vi.fn(async (_item: AttachmentMetadata) => {})
        const mounted = renderPanel({ onRemoveAttachment })

        try {
            // Act
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(onRemoveAttachment).toHaveBeenCalledWith(attachment)
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing add control", async () => {
        // Arrange
        const mounted = renderPanel()

        try {
            // Act
            button(mounted.container, "Add attachment").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Add attachment")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing open control", async () => {
        // Arrange
        const mounted = renderPanel()

        try {
            // Act
            button(mounted.container, "Open").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Open")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing remove control", async () => {
        // Arrange
        const mounted = renderPanel()

        try {
            // Act
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Remove")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })
})

describe("GUI board attachment wiring", () => {
    it("opens an attachment through the board", async () => {
        // Arrange
        const { mounted, bridge } = mountBoard()
        try {
            await flush()
            await openBoardDetail(mounted.container)

            // Act
            button(mounted.container, "Open").click()
            await flush()

            // Assert
            expect(bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "open_attachment",
                params: { id: "T-0001", attachment_id: "A-0001" },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("removes an attachment through the board", async () => {
        // Arrange
        const { mounted, bridge, dialogs } = mountBoard()
        try {
            await flush()
            await openBoardDetail(mounted.container)

            // Act
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(dialogs.confirm).toHaveBeenCalled()
            expect(bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "remove_attachment",
                params: { id: "T-0001", attachment_id: "A-0001" },
            })
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI attachment boundary", () => {
    it("spawns detached and unreferences", () => {
        // Arrange
        const unref = vi.fn()
        const spawnProcess = vi.fn(() => ({ on: vi.fn(), unref }))

        // Act
        detachedRunner(spawnProcess)("open", ["/repo/file.png"])

        // Assert
        expect(spawnProcess).toHaveBeenCalledWith("open", ["/repo/file.png"], {
            detached: true,
            stdio: "ignore",
        })
        expect(unref).toHaveBeenCalledOnce()
    })

    it("registers a child error listener", () => {
        // Arrange
        const on = vi.fn()
        const spawnProcess = vi.fn(() => ({ on, unref: vi.fn() }))

        // Act
        detachedRunner(spawnProcess)("open", ["/repo/file.png"])

        // Assert
        expect(on).toHaveBeenCalledWith("error", expect.any(Function))
    })

    it("swallows a child spawn error", () => {
        // Arrange
        const listener = detachedRunnerErrorListener()

        // Act
        let thrown: unknown
        try {
            listener?.(new Error("ENOENT"))
        } catch (error) {
            thrown = error
        }

        // Assert
        expect(thrown).toBeUndefined()
    })

    it("reads a local attachment", async () => {
        // Arrange
        const directory = await mkdtemp(join(tmpdir(), "fleet-attachment-"))
        const path = join(directory, "notes.txt")
        await writeFile(path, "hi")

        try {
            // Act
            const bytes = await readLocalAttachment(path)

            // Assert
            expect(new TextDecoder().decode(bytes)).toBe("hi")
        } finally {
            await rm(directory, { recursive: true, force: true })
        }
    })

    it("rejects an oversize file before reading it", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const reader = localAttachmentReader({ size: async () => 11, read }, 10)

        // Act
        const act = reader("/repo/big.bin")

        // Assert
        await expect(act).rejects.toThrow("attachment is 11 bytes; the limit is 10 bytes")
        expect(read).not.toHaveBeenCalled()
    })

    it("reads a file within the limit", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([7]))
        const reader = localAttachmentReader({ size: async () => 10, read }, 10)

        // Act
        const bytes = await reader("/repo/small.bin")

        // Assert
        expect([...bytes]).toEqual([7])
    })

    // The board's canonical limit is AttachmentRules.MaxByteSize in
    // src/OcFleet.Core/FleetAttachments.cs. The plugin mirrors it in
    // MAX_ATTACHMENT_BYTES so it can precheck before reading; the two are kept
    // in sync by review and the pin test below fails if they drift.
    it("uses the board limit by default", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const reader = localAttachmentReader({ size: async () => MAX_ATTACHMENT_BYTES, read })

        // Act
        const bytes = await reader("/repo/limit.bin")

        // Assert
        expect([...bytes]).toEqual([1])
    })

    it("pins the attachment size limit to the board rule", async () => {
        // Arrange
        const source = await readFile(
            fileURLToPath(new NodeURL("../../src/OcFleet.Core/FleetAttachments.cs", import.meta.url)),
            "utf8",
        )
        const match = /public const int MaxByteSize = (\d+) \* (\d+) \* (\d+);/.exec(source)
        if (!match) throw new Error("AttachmentRules.MaxByteSize was not found in FleetAttachments.cs")
        const boardLimit = Number(match[1]) * Number(match[2]) * Number(match[3])

        // Act
        const limit = MAX_ATTACHMENT_BYTES

        // Assert
        expect(limit).toBe(boardLimit)
    })
})

describe("TUI attachment detail", () => {
    it("renders metadata, count, and stored path", () => {
        // Arrange
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] })

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""

            // Assert
            expect(rendered).toContain("Attachments (1)")
            expect(rendered).toContain("diagram.png")
            expect(rendered).toContain("attachments/T-0001/A-0001")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the empty attachment state", () => {
        // Arrange
        const mounted = mountDetail(makeTask())

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""

            // Assert
            expect(rendered).toContain("Attachments (0)")
            expect(rendered).toContain("no attachments")
        } finally {
            mounted.dispose()
        }
    })

    it("dispatches open", async () => {
        // Arrange
        const handler = vi.fn()
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] }, handler)

        try {
            // Act
            press(mounted.container, "[ open ]")
            await flush()

            // Assert
            expect(handler).toHaveBeenCalledWith("open", attachment)
        } finally {
            mounted.dispose()
        }
    })

    it("dispatches remove", async () => {
        // Arrange
        const handler = vi.fn()
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] }, handler)

        try {
            // Act
            press(mounted.container, "[ remove ]")
            await flush()

            // Assert
            expect(handler).toHaveBeenCalledWith("remove", attachment)
        } finally {
            mounted.dispose()
        }
    })

    it("dispatches add", async () => {
        // Arrange
        const handler = vi.fn()
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] }, handler)

        try {
            // Act
            press(mounted.container, "[ add attachment ]")
            await flush()

            // Assert
            expect(handler).toHaveBeenCalledWith("add")
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing open handler", async () => {
        // Arrange
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] })

        try {
            // Act
            press(mounted.container, "[ open ]")
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("[ open ]")
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing remove handler", async () => {
        // Arrange
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] })

        try {
            // Act
            press(mounted.container, "[ remove ]")
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("[ remove ]")
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates a missing add handler", async () => {
        // Arrange
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] })

        try {
            // Act
            press(mounted.container, "[ add attachment ]")
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("[ add attachment ]")
        } finally {
            mounted.dispose()
        }
    })
})
