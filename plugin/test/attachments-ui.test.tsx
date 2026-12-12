import type { JSX } from "solid-js"
import { createComponent } from "solid-js"
import { render } from "solid-js/web"
import { PluginContextProvider } from "@opencode/plugin/tui"
import { mkdtemp, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { afterEach, describe, expect, it, vi } from "vitest"
import {
    attachmentCount,
    attachmentPath,
    attachmentRows,
    attachmentSize,
    renderTaskDetail,
    type AttachmentMetadata,
    type AttachmentTask,
} from "../src/ui-model.ts"
import {
    base64FromBytes,
    createAttachmentActions,
    createLocalAttachmentPicker,
    createTuiAttachmentHandler,
    listAttachments,
    mediaTypeForFile,
    openAttachment,
    pickAttachmentFromInput,
    readPickedFile,
    readPickedFileFromInput,
    refreshDetailTask,
    removeAttachment,
    revealStoredAttachment,
    runAttachmentSafely,
    selectAttachment,
    storedAttachmentRevealer,
    storedFileOpener,
    addAttachment,
    attachmentPick,
    type ActionApi,
    type AttachmentPick,
} from "../src/ui-actions.ts"
import {
    Board,
    createBrowserAddAttachment,
    createBrowserAttachmentPicker,
    createBrowserFileInput,
    guiAttachmentPorts,
    guiAttachmentReveal,
    TaskDetailPanel,
    type ShellContext,
} from "../src/gui.tsx"
import { DetailView, detachedRunner, readLocalAttachment } from "../src/tui.tsx"
import type { BoardTask } from "../src/tui-types.ts"
import type { TaskDetail } from "../src/gui-controller.ts"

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

function fakeFile(name = "diagram.png", type = "image/png", bytes = [1, 2, 3]): File {
    return new File([new Uint8Array(bytes)], name, { type })
}

function fakeApi(overrides: Partial<ActionApi> = {}) {
    const call = vi.fn(async (_method: string, _params?: Record<string, unknown>): Promise<unknown> => undefined)
    const alert = vi.fn(async (_title: string, _text: string) => {})
    const confirm = vi.fn(async (_title: string, _text: string) => true)
    const prompt = vi.fn(async (_title: string, _options?: unknown) => undefined as string | undefined)
    const select = vi.fn(async (_title: string, _options: unknown, _current?: unknown): Promise<unknown> => undefined)
    const toast = vi.fn((_text: string, _variant: string) => {})
    const api = {
        root: "/repo",
        call,
        alert,
        confirm,
        prompt,
        select,
        toast,
        ...overrides,
    } as ActionApi
    return { api, call, alert, confirm, prompt, select, toast }
}

function guiTask(overrides: Partial<TaskDetail & AttachmentTask> = {}): TaskDetail & AttachmentTask {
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
    }
}

function makeTask(overrides: Partial<BoardTask & AttachmentTask> = {}): BoardTask & AttachmentTask {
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

function clickableCard(container: HTMLElement, text: string) {
    const found = [...container.querySelectorAll<HTMLElement>("div")].find(
        (element) => element.textContent?.includes(text) && element.style.cursor === "pointer",
    )
    if (!found) throw new Error(`clickable card not found: ${text}\n${container.textContent ?? ""}`)
    return found
}

afterEach(() => {
    document.body.innerHTML = ""
})

describe("attachment model", () => {
    it("counts the attachment list", () => {
        // Arrange
        const task = { id: "T-0001", attachments: [attachment] }

        // Act
        const count = attachmentCount(task)

        // Assert
        expect(count).toBe(1)
    })

    it("falls back to the attachment count field", () => {
        // Arrange
        const task = { id: "T-0001", attachment_count: 3 }

        // Act
        const count = attachmentCount(task)

        // Assert
        expect(count).toBe(3)
    })

    it("reports zero when no attachment metadata is present", () => {
        // Arrange
        const task = { id: "T-0001" }

        // Act
        const count = attachmentCount(task)

        // Assert
        expect(count).toBe(0)
    })

    it.each([
        [512, "512 B"],
        [2048, "2.0 KiB"],
        [2 * 1024 * 1024, "2.0 MiB"],
    ])("renders %i bytes as %s", (bytes, expected) => {
        // Arrange
        const size = bytes

        // Act
        const label = attachmentSize(size)

        // Assert
        expect(label).toBe(expected)
    })

    it("renders deterministic metadata rows", () => {
        // Arrange
        const rows = attachmentRows([attachment])

        // Act
        const rendered = rows[0]

        // Assert
        expect(rendered).toContain("A-0001")
        expect(rendered).toContain("diagram.png")
        expect(rendered).toContain("image/png")
        expect(rendered).toContain("2.0 KiB")
    })

    it("joins a root and a stored relative path", () => {
        // Arrange
        const root = "/repo/"
        const storagePath = "/attachments/T-0001/A-0001"

        // Act
        const path = attachmentPath(root, storagePath)

        // Assert
        expect(path).toBe("/repo/attachments/T-0001/A-0001")
    })

    it("adds an attachments block to the shared detail render", () => {
        // Arrange
        const task = makeTask({ attachments: [attachment] })

        // Act
        const rendered = renderTaskDetail(task)

        // Assert
        expect(rendered).toContain("## Attachments")
        expect(rendered).toContain("- A-0001 · diagram.png · image/png · 2.0 KiB")
    })

    it("omits the attachments block when the task has none", () => {
        // Arrange
        const task = makeTask()

        // Act
        const rendered = renderTaskDetail(task)

        // Assert
        expect(rendered).not.toContain("## Attachments")
    })
})

describe("attachment commands", () => {
    it.each([
        ["photo.PNG", "image/png"],
        ["notes.txt", "text/plain"],
        ["archive.xyz", ""],
        ["no-extension", ""],
    ])("maps %s to %s", (name, expected) => {
        // Arrange
        const fileName = name

        // Act
        const mediaType = mediaTypeForFile(fileName)

        // Assert
        expect(mediaType).toBe(expected)
    })

    it("base64-encodes bytes", () => {
        // Arrange
        const bytes = new Uint8Array([104, 105])

        // Act
        const encoded = base64FromBytes(bytes)

        // Assert
        expect(encoded).toBe("aGk=")
    })

    it("uses a supplied media type", () => {
        // Arrange
        const bytes = new Uint8Array([1, 2])

        // Act
        const pick = attachmentPick("file.png", "image/png", bytes)

        // Assert
        expect(pick.media_type).toBe("image/png")
    })

    it("derives the media type when one is not supplied", () => {
        // Arrange
        const bytes = new Uint8Array([1, 2])

        // Act
        const pick = attachmentPick("file.png", "", bytes)

        // Assert
        expect(pick.media_type).toBe("image/png")
    })

    it("reads a picked file", async () => {
        // Arrange
        const file = fakeFile()

        // Act
        const pick = await readPickedFile(file)

        // Assert
        expect(pick.file_name).toBe("diagram.png")
        expect(pick.media_type).toBe("image/png")
        expect(pick.content).toBe("AQID")
    })

    it("reads a file input and clears its value", async () => {
        // Arrange
        const input = { files: [fakeFile()], value: "diagram.png" }

        // Act
        const pick = await readPickedFileFromInput(input)

        // Assert
        expect(pick?.file_name).toBe("diagram.png")
        expect(input.value).toBe("")
    })

    it("returns undefined for an empty file input", async () => {
        // Arrange
        const input = { files: null, value: "diagram.png" }

        // Act
        const pick = await readPickedFileFromInput(input)

        // Assert
        expect(pick).toBeUndefined()
        expect(input.value).toBe("")
    })

    it("sends a picked input file to the add callback", async () => {
        // Arrange
        const input = { files: [fakeFile()], value: "" }
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await pickAttachmentFromInput(input, add)

        // Assert
        expect(add).toHaveBeenCalledOnce()
    })

    it("does not call the add callback when the input is empty", async () => {
        // Arrange
        const input = { files: null, value: "" }
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await pickAttachmentFromInput(input, add)

        // Assert
        expect(add).not.toHaveBeenCalled()
    })

    it.each([
        ["darwin", "open", ["/repo/file.png"]],
        ["win32", "cmd", ["/c", "start", "", "/repo/file.png"]],
        ["linux", "xdg-open", ["/repo/file.png"]],
    ])("builds the %s opener", (platform, command, args) => {
        // Arrange
        const run = vi.fn((_command: string, _args: string[]) => {})

        // Act
        storedFileOpener(platform, run)("/repo/file.png")

        // Assert
        expect(run).toHaveBeenCalledWith(command, args)
    })

    it("resolves a stored attachment path before revealing it", () => {
        // Arrange
        const reveal = vi.fn((_path: string) => {})

        // Act
        storedAttachmentRevealer(() => "/repo/", reveal)(attachment)

        // Assert
        expect(reveal).toHaveBeenCalledWith("/repo/attachments/T-0001/A-0001")
    })

    it("creates a browser file input", () => {
        // Arrange
        const create = createBrowserFileInput

        // Act
        const element = create()

        // Assert
        expect(element.tagName).toBe("INPUT")
    })

    it("reads the selected file from the browser picker", async () => {
        // Arrange
        const input = document.createElement("input")
        const pick = createBrowserAttachmentPicker(() => input)
        const pending = pick()
        Object.defineProperty(input, "files", { value: [fakeFile()], configurable: true })

        // Act
        input.dispatchEvent(new Event("change"))
        const result = await pending

        // Assert
        expect(result?.file_name).toBe("diagram.png")
    })

    it("resolves undefined when the browser picker is cancelled", async () => {
        // Arrange
        const input = document.createElement("input")
        const pick = createBrowserAttachmentPicker(() => input)
        const pending = pick()

        // Act
        input.dispatchEvent(new Event("cancel"))
        const result = await pending

        // Assert
        expect(result).toBeUndefined()
    })

    it("adds a picked browser file", async () => {
        // Arrange
        const pick = vi.fn(async () => ({ file_name: "a.txt", media_type: "text/plain", content: "aGk=" }))
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await createBrowserAddAttachment(pick, add)()

        // Assert
        expect(add).toHaveBeenCalledOnce()
    })

    it("skips the add when the browser picker is cancelled", async () => {
        // Arrange
        const pick = vi.fn(async () => undefined)
        const add = vi.fn(async (_pick: AttachmentPick) => {})

        // Act
        await createBrowserAddAttachment(pick, add)()

        // Assert
        expect(add).not.toHaveBeenCalled()
    })

    it("returns undefined when the TUI path prompt is cancelled", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const picker = createLocalAttachmentPicker({
            prompt: async () => undefined,
            read,
            fileName: (path) => path,
        })

        // Act
        const pick = await picker()

        // Assert
        expect(pick).toBeUndefined()
        expect(read).not.toHaveBeenCalled()
    })

    it("returns undefined when the TUI path prompt is blank", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([1]))
        const picker = createLocalAttachmentPicker({
            prompt: async () => "   ",
            read,
            fileName: (path) => path,
        })

        // Act
        const pick = await picker()

        // Assert
        expect(pick).toBeUndefined()
        expect(read).not.toHaveBeenCalled()
    })

    it("reads a trimmed TUI path", async () => {
        // Arrange
        const read = vi.fn(async (_path: string) => new Uint8Array([104, 105]))
        const picker = createLocalAttachmentPicker({
            prompt: async () => "  /tmp/notes.txt  ",
            read,
            fileName: (path) => path.split("/").pop() ?? "",
        })

        // Act
        const pick = await picker()

        // Assert
        expect(read).toHaveBeenCalledWith("/tmp/notes.txt")
        expect(pick).toEqual({ file_name: "notes.txt", media_type: "text/plain", content: "aGk=" })
    })

    it("lists attachments through the read command", async () => {
        // Arrange
        const { api, call } = fakeApi()
        call.mockResolvedValue([attachment])

        // Act
        const listed = await listAttachments(api, { id: "T-0001" })

        // Assert
        expect(call).toHaveBeenCalledWith("attachments", { id: "T-0001" })
        expect(listed).toEqual([attachment])
    })

    it("reports an empty attachment list", async () => {
        // Arrange
        const { api, call, toast } = fakeApi()
        call.mockResolvedValue([])

        // Act
        const selected = await selectAttachment(api, { id: "T-0001" })

        // Assert
        expect(selected).toBeUndefined()
        expect(toast).toHaveBeenCalledWith("T-0001 has no attachments", "info")
    })

    it("selects an attachment by id", async () => {
        // Arrange
        const { api, call, select } = fakeApi()
        call.mockResolvedValue([attachment])
        select.mockResolvedValue("A-0001")

        // Act
        const selected = await selectAttachment(api, { id: "T-0001" })

        // Assert
        expect(selected).toEqual(attachment)
    })

    it("returns undefined for an unknown selected id", async () => {
        // Arrange
        const { api, call, select } = fakeApi()
        call.mockResolvedValue([attachment])
        select.mockResolvedValue("A-9999")

        // Act
        const selected = await selectAttachment(api, { id: "T-0001" })

        // Assert
        expect(selected).toBeUndefined()
    })

    it("adds an attachment through the command", async () => {
        // Arrange
        const { api, call, toast } = fakeApi()
        const pick = { file_name: "a.txt", media_type: "text/plain", content: "aGk=" }

        // Act
        await addAttachment(api, { id: "T-0001" }, pick)

        // Assert
        expect(call).toHaveBeenCalledWith("attach_file", {
            id: "T-0001",
            file_name: "a.txt",
            media_type: "text/plain",
            content: "aGk=",
        })
        expect(toast).toHaveBeenCalledWith("T-0001 attachment added", "success")
    })

    it("opens an attachment and reveals the stored file", async () => {
        // Arrange
        const { api, call, alert } = fakeApi()
        call.mockResolvedValue({ content_base64: "aGk=" })
        const reveal = vi.fn(async (_attachment: AttachmentMetadata) => {})

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment, reveal)

        // Assert
        expect(call).toHaveBeenCalledWith("open_attachment", { id: "T-0001", attachment_id: "A-0001" })
        expect(reveal).toHaveBeenCalledWith(attachment)
        expect(alert).not.toHaveBeenCalled()
    })

    it("alerts attachment metadata when no reveal host exists", async () => {
        // Arrange
        const { api, call, alert } = fakeApi()
        call.mockResolvedValue({ content_base64: "aGk=" })

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        expect(alert).toHaveBeenCalledWith("Attachment diagram.png", expect.stringContaining("bytes 4"))
    })

    it("alerts zero bytes when the open response is empty", async () => {
        // Arrange
        const { api, call, alert } = fakeApi()
        call.mockResolvedValue(undefined)

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        expect(alert).toHaveBeenCalledWith("Attachment diagram.png", expect.stringContaining("bytes 0"))
    })

    it("does not remove an attachment when confirmation is declined", async () => {
        // Arrange
        const { api, call, confirm } = fakeApi()
        confirm.mockResolvedValue(false)

        // Act
        await removeAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        expect(call).not.toHaveBeenCalled()
    })

    it("removes an attachment after confirmation", async () => {
        // Arrange
        const { api, call, toast } = fakeApi()

        // Act
        await removeAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        expect(call).toHaveBeenCalledWith("remove_attachment", { id: "T-0001", attachment_id: "A-0001" })
        expect(toast).toHaveBeenCalledWith("T-0001 attachment removed", "success")
    })

    it("refreshes after a successful command", async () => {
        // Arrange
        const { api } = fakeApi()
        const refresh = vi.fn(async () => {})

        // Act
        await runAttachmentSafely(api, "add", async () => {}, refresh)

        // Assert
        expect(refresh).toHaveBeenCalledOnce()
    })

    it("runs without a refresh port", async () => {
        // Arrange
        const { api, toast } = fakeApi()
        const work = vi.fn(async () => {})

        // Act
        await runAttachmentSafely(api, "add", work)

        // Assert
        expect(work).toHaveBeenCalledOnce()
        expect(toast).not.toHaveBeenCalled()
    })

    it("surfaces an Error from a command", async () => {
        // Arrange
        const { api, toast } = fakeApi()

        // Act
        await runAttachmentSafely(api, "add", async () => {
            throw new Error("invalid_media_type")
        })

        // Assert
        expect(toast).toHaveBeenCalledWith("Attachment add failed: invalid_media_type", "error")
    })

    it("surfaces a non-Error from a command", async () => {
        // Arrange
        const { api, toast } = fakeApi()

        // Act
        await runAttachmentSafely(api, "add", async () => {
            throw "oversize"
        })

        // Assert
        expect(toast).toHaveBeenCalledWith("Attachment add failed: oversize", "error")
    })

    it("no-ops attachment actions without a task", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => null })

        // Act
        await actions.add({ file_name: "a.txt", media_type: "text/plain", content: "" })
        await actions.open(attachment)
        await actions.remove(attachment)

        // Assert
        expect(call).not.toHaveBeenCalled()
    })

    it("runs all attachment actions for the active task", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => ({ id: "T-0001" }) })

        // Act
        await actions.add({ file_name: "a.txt", media_type: "text/plain", content: "" })
        await actions.open(attachment)
        await actions.remove(attachment)

        // Assert
        expect(call).toHaveBeenCalledWith("attach_file", expect.any(Object))
        expect(call).toHaveBeenCalledWith("open_attachment", { id: "T-0001", attachment_id: "A-0001" })
        expect(call).toHaveBeenCalledWith("remove_attachment", { id: "T-0001", attachment_id: "A-0001" })
    })

    it("surfaces an attachment action failure", async () => {
        // Arrange
        const { api, call, toast } = fakeApi()
        call.mockRejectedValue(new Error("missing_file"))
        const actions = createAttachmentActions({ api, task: () => ({ id: "T-0001" }) })

        // Act
        await actions.add({ file_name: "a.txt", media_type: "text/plain", content: "" })

        // Assert
        expect(toast).toHaveBeenCalledWith("Attachment add failed: missing_file", "error")
    })

    it("reopens the detail after a command", async () => {
        // Arrange
        const detail = { id: "T-0001" }
        const open = vi.fn(async (_task: { id: string }) => {})
        const refresh = vi.fn(async () => {})

        // Act
        await refreshDetailTask(() => ({ detail }), refresh, open)()

        // Assert
        expect(open).toHaveBeenCalledWith(detail)
        expect(refresh).not.toHaveBeenCalled()
    })

    it("refreshes the list when no detail is open", async () => {
        // Arrange
        const open = vi.fn(async (_task: { id: string }) => {})
        const refresh = vi.fn(async () => {})

        // Act
        await refreshDetailTask(() => ({ detail: null }), refresh, open)()

        // Assert
        expect(refresh).toHaveBeenCalledOnce()
        expect(open).not.toHaveBeenCalled()
    })

    it("no-ops TUI attachment actions without an open detail", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: null }),
            pick: async () => undefined,
            reveal: () => {},
            refresh: async () => {},
        })

        // Act
        await handler("add")

        // Assert
        expect(call).not.toHaveBeenCalled()
    })

    it("no-ops a TUI add when the picker is cancelled", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => undefined,
            reveal: () => {},
            refresh: async () => {},
        })

        // Act
        await handler("add")

        // Assert
        expect(call).not.toHaveBeenCalled()
    })

    it("adds a picked TUI attachment and refreshes", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const refresh = vi.fn(async () => {})
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => ({ file_name: "a.txt", media_type: "text/plain", content: "" }),
            reveal: () => {},
            refresh,
        })

        // Act
        await handler("add")

        // Assert
        expect(call).toHaveBeenCalledWith("attach_file", expect.objectContaining({ id: "T-0001" }))
        expect(refresh).toHaveBeenCalledOnce()
    })

    it("no-ops TUI open without an attachment", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => undefined,
            reveal: () => {},
            refresh: async () => {},
        })

        // Act
        await handler("open")

        // Assert
        expect(call).not.toHaveBeenCalled()
    })

    it("opens a TUI attachment through the reveal host", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const reveal = vi.fn((_attachment: AttachmentMetadata) => {})
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => undefined,
            reveal,
            refresh: async () => {},
        })

        // Act
        await handler("open", attachment)

        // Assert
        expect(call).toHaveBeenCalledWith("open_attachment", { id: "T-0001", attachment_id: "A-0001" })
        expect(reveal).toHaveBeenCalledWith(attachment)
    })

    it("removes a TUI attachment after confirmation", async () => {
        // Arrange
        const { api, call } = fakeApi()
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => undefined,
            reveal: () => {},
            refresh: async () => {},
        })

        // Act
        await handler("remove", attachment)

        // Assert
        expect(call).toHaveBeenCalledWith("remove_attachment", { id: "T-0001", attachment_id: "A-0001" })
    })

    it("resolves a stored path through the reveal closure", async () => {
        // Arrange
        const reveal = vi.fn(async (_path: string) => {})

        // Act
        await revealStoredAttachment("/repo/", attachment, reveal)()

        // Assert
        expect(reveal).toHaveBeenCalledWith("/repo/attachments/T-0001/A-0001")
    })
})

describe("GUI attachment surface", () => {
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
        await ports.prompt("Title", { description: "Desc", placeholder: "Path", value: "/tmp" })

        // Assert
        expect(dialogs.prompt).toHaveBeenCalledWith({
            title: "Title",
            description: "Desc",
            placeholder: "Path",
            value: "/tmp",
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

    it("wires board attachment open and remove controls", async () => {
        // Arrange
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
            loop: vi.fn(async () => ({ paused: false, running: false, ticks: 0 })),
        }
        const shell = { ...ctx, main: () => bridge } as ShellContext
        const mounted = mount(() =>
            createComponent(Board, {
                ctx: shell,
                session: { directory: "/repo", id: "ses_current", server: { id: "srv_1" } } as never,
            }),
        )

        try {
            await flush()
            clickableCard(mounted.container, "Alpha").click()
            await flush()

            // Act
            button(mounted.container, "Open").click()
            await flush()
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(dialogs.confirm).toHaveBeenCalled()
            expect(bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "open_attachment",
                params: { id: "T-0001", attachment_id: "A-0001" },
            })
            expect(bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "remove_attachment",
                params: { id: "T-0001", attachment_id: "A-0001" },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("renders attachment metadata and count in the task detail", () => {
        // Arrange
        const { ctx } = createShell()
        const mounted = mount(() =>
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
            }),
        )

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""

            // Assert
            expect(rendered).toContain("Attachments (1)")
            expect(rendered).toContain("diagram.png")
            expect(rendered).toContain("image/png")
            expect(rendered).toContain("2.0 KiB")
        } finally {
            mounted.dispose()
        }
    })

    it("shows the empty attachment state with the fallback count", () => {
        // Arrange
        const { ctx } = createShell()
        const mounted = mount(() =>
            createComponent(TaskDetailPanel, {
                ctx,
                id: "T-0001",
                task: guiTask({ attachment_count: 2 }) as never,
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
            }),
        )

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

    it("invokes the attachment callbacks from the detail controls", async () => {
        // Arrange
        const { ctx } = createShell()
        const onAddAttachment = vi.fn(async () => {})
        const onOpenAttachment = vi.fn(async (_item: AttachmentMetadata) => {})
        const onRemoveAttachment = vi.fn(async (_item: AttachmentMetadata) => {})
        const mounted = mount(() =>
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
                onAddAttachment,
                onOpenAttachment,
                onRemoveAttachment,
                onActions: () => {},
                onOpenTask: () => {},
            }),
        )

        try {
            // Act
            button(mounted.container, "Add attachment").click()
            button(mounted.container, "Open").click()
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(onAddAttachment).toHaveBeenCalledOnce()
            expect(onOpenAttachment).toHaveBeenCalledWith(attachment)
            expect(onRemoveAttachment).toHaveBeenCalledWith(attachment)
        } finally {
            mounted.dispose()
        }
    })

    it("tolerates missing attachment callbacks", async () => {
        // Arrange
        const { ctx } = createShell()
        const mounted = mount(() =>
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
            }),
        )

        try {
            // Act
            button(mounted.container, "Add attachment").click()
            button(mounted.container, "Open").click()
            button(mounted.container, "Remove").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Open")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })
})

describe("TUI attachment surface", () => {
    it("spawns a detached process", () => {
        // Arrange
        const unref = vi.fn()
        const spawnProcess = vi.fn(() => ({ unref }))

        // Act
        detachedRunner(spawnProcess)("open", ["/repo/file.png"])

        // Assert
        expect(spawnProcess).toHaveBeenCalledWith("open", ["/repo/file.png"], { detached: true, stdio: "ignore" })
        expect(unref).toHaveBeenCalledOnce()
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

    it("renders attachment metadata and dispatches open, remove, and add", async () => {
        // Arrange
        const handler = vi.fn()
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] }, handler)

        try {
            // Act
            const rendered = mounted.container.textContent ?? ""
            press(mounted.container, "[ open ]")
            press(mounted.container, "[ remove ]")
            press(mounted.container, "[ add attachment ]")
            await flush()

            // Assert
            expect(rendered).toContain("Attachments (1)")
            expect(rendered).toContain("diagram.png")
            expect(handler).toHaveBeenCalledWith("open", attachment)
            expect(handler).toHaveBeenCalledWith("remove", attachment)
            expect(handler).toHaveBeenCalledWith("add")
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

    it("tolerates attachment controls without a handler", async () => {
        // Arrange
        const mounted = mountDetail({ ...makeTask(), attachments: [attachment] })

        try {
            // Act
            press(mounted.container, "[ open ]")
            press(mounted.container, "[ remove ]")
            press(mounted.container, "[ add attachment ]")
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("Attachments (1)")
        } finally {
            mounted.dispose()
        }
    })
})
