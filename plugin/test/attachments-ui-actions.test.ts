import assert from "node:assert/strict"
import { describe, it } from "node:test"
import {
    attachmentCount,
    attachmentPath,
    attachmentRows,
    attachmentSize,
    renderTaskDetail,
    type AttachmentMetadata,
} from "../src/ui-model.ts"
import {
    addAttachment,
    attachmentPick,
    base64FromBytes,
    createAttachmentActions,
    createLocalAttachmentPicker,
    createTuiAttachmentHandler,
    mediaTypeForFile,
    openAttachment,
    readPickedFile,
    readPickedFileFromInput,
    refreshDetailTask,
    removeAttachment,
    runAttachmentSafely,
    storedAttachmentRevealer,
    storedFileOpener,
    type ActionApi,
    type AttachmentFile,
    type AttachmentInput,
} from "../src/ui-actions.ts"
import type { BoardTask } from "../src/tui-types.ts"

// Test kinds: command, model, and picker tests are state-based unit/microtests
// over injected ports. The attachment actions and TUI handler tests are
// collaboration tests between command handlers and those ports. There is no
// process, filesystem, git, or network boundary in this file.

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

function fakeFile(name = "diagram.png", type = "image/png", bytes = [1, 2, 3]): AttachmentFile {
    return {
        name,
        type,
        async arrayBuffer() {
            return new Uint8Array(bytes).buffer
        },
    }
}

function fakeApi(overrides: Partial<ActionApi> = {}) {
    const calls: Array<{ method: string; params?: Record<string, unknown> }> = []
    const toasts: Array<{ text: string; variant: string }> = []
    const alerts: Array<{ title: string; text: string }> = []
    let confirmed = true
    const api = {
        root: "/repo",
        call: async (method: string, params?: Record<string, unknown>) => {
            calls.push({ method, params })
            return undefined
        },
        alert: async (title: string, text: string) => {
            alerts.push({ title, text })
        },
        confirm: async () => confirmed,
        prompt: async () => undefined,
        select: async () => undefined,
        toast: (text: string, variant: string) => {
            toasts.push({ text, variant })
        },
        ...overrides,
    } as ActionApi
    return {
        api,
        calls,
        toasts,
        alerts,
        setConfirmed: (value: boolean) => {
            confirmed = value
        },
    }
}

function makeTask(
    overrides: Partial<BoardTask & { attachments?: AttachmentMetadata[]; attachment_count?: number }> = {},
): BoardTask & { attachments?: AttachmentMetadata[]; attachment_count?: number } {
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

describe("attachment model", () => {
    it("counts the attachment list", () => {
        // Arrange
        const task = { id: "T-0001", attachments: [attachment] }

        // Act
        const count = attachmentCount(task)

        // Assert
        assert.equal(count, 1)
    })

    it("falls back to the attachment count field", () => {
        // Arrange
        const task = { id: "T-0001", attachment_count: 3 }

        // Act
        const count = attachmentCount(task)

        // Assert
        assert.equal(count, 3)
    })

    it("reports zero without attachment metadata", () => {
        // Arrange
        const task = { id: "T-0001" }

        // Act
        const count = attachmentCount(task)

        // Assert
        assert.equal(count, 0)
    })

    for (const [bytes, expected] of [
        [512, "512 B"],
        [2048, "2.0 KiB"],
        [2 * 1024 * 1024, "2.0 MiB"],
    ] as const) {
        it(`renders ${bytes} bytes as ${expected}`, () => {
            // Arrange
            const size = bytes

            // Act
            const label = attachmentSize(size)

            // Assert
            assert.equal(label, expected)
        })
    }

    it("renders deterministic metadata rows", () => {
        // Arrange
        const rows = attachmentRows([attachment])

        // Act
        const rendered = rows[0]

        // Assert
        assert.match(rendered, /A-0001 · diagram\.png · image\/png · 2\.0 KiB/)
    })

    it("joins a root and a stored relative path", () => {
        // Arrange
        const root = "/repo/"
        const storagePath = "/attachments/T-0001/A-0001"

        // Act
        const path = attachmentPath(root, storagePath)

        // Assert
        assert.equal(path, "/repo/attachments/T-0001/A-0001")
    })

    it("adds the attachments block to the shared detail render", () => {
        // Arrange
        const task = makeTask({ attachments: [attachment] })

        // Act
        const rendered = renderTaskDetail(task).join("\n")

        // Assert
        assert.match(rendered, /## Attachments/)
        assert.match(rendered, /- A-0001 · diagram\.png · image\/png · 2\.0 KiB/)
    })

    it("omits the attachments block when empty", () => {
        // Arrange
        const task = makeTask()

        // Act
        const rendered = renderTaskDetail(task).join("\n")

        // Assert
        assert.doesNotMatch(rendered, /## Attachments/)
    })
})

describe("attachment commands", () => {
    for (const [name, expected] of [
        ["photo.PNG", "image/png"],
        ["before.svg", "image/svg+xml"],
        ["notes.txt", "text/plain"],
        ["archive.xyz", ""],
        ["no-extension", ""],
    ] as const) {
        it(`maps ${name} to ${expected || "no media type"}`, () => {
            // Arrange
            const fileName = name

            // Act
            const mediaType = mediaTypeForFile(fileName)

            // Assert
            assert.equal(mediaType, expected)
        })
    }

    it("base64-encodes bytes", () => {
        // Arrange
        const bytes = new Uint8Array([104, 105])

        // Act
        const encoded = base64FromBytes(bytes)

        // Assert
        assert.equal(encoded, "aGk=")
    })

    it("uses a supplied media type", () => {
        // Arrange
        const bytes = new Uint8Array([1, 2])

        // Act
        const pick = attachmentPick("file.png", "image/png", bytes)

        // Assert
        assert.equal(pick.media_type, "image/png")
    })

    it("derives a media type when blank", () => {
        // Arrange
        const bytes = new Uint8Array([1, 2])

        // Act
        const pick = attachmentPick("file.png", "", bytes)

        // Assert
        assert.equal(pick.media_type, "image/png")
    })

    it("reads a picked file", async () => {
        // Arrange
        const file = fakeFile()

        // Act
        const pick = await readPickedFile(file)

        // Assert
        assert.deepEqual(pick, { file_name: "diagram.png", media_type: "image/png", content: "AQID" })
    })

    it("reads and clears a file input", async () => {
        // Arrange
        const input: AttachmentInput = { files: [fakeFile()], value: "diagram.png" }

        // Act
        const pick = await readPickedFileFromInput(input)

        // Assert
        assert.equal(pick?.file_name, "diagram.png")
        assert.equal(input.value, "")
    })

    it("returns undefined for an empty file input", async () => {
        // Arrange
        const input: AttachmentInput = { files: null, value: "diagram.png" }

        // Act
        const pick = await readPickedFileFromInput(input)

        // Assert
        assert.equal(pick, undefined)
        assert.equal(input.value, "")
    })

    for (const [platform, command, args] of [
        ["darwin", "open", ["/repo/file.png"]],
        ["win32", "cmd", ["/c", "start", "", "/repo/file.png"]],
        ["linux", "xdg-open", ["/repo/file.png"]],
    ] as const) {
        it(`builds the ${platform} opener`, () => {
            // Arrange
            const launches: Array<{ command: string; args: readonly string[] }> = []
            const run = (nextCommand: string, nextArgs: string[]) => {
                launches.push({ command: nextCommand, args: nextArgs })
            }

            // Act
            storedFileOpener(platform, run)("/repo/file.png")

            // Assert
            assert.deepEqual(launches, [{ command, args }])
        })
    }

    it("resolves a stored path before revealing", () => {
        // Arrange
        const paths: string[] = []

        // Act
        storedAttachmentRevealer(
            () => "/repo/",
            (path) => paths.push(path),
        )(attachment)

        // Assert
        assert.deepEqual(paths, ["/repo/attachments/T-0001/A-0001"])
    })

    it("returns undefined when the path prompt is cancelled", async () => {
        // Arrange
        const reads: string[] = []
        const picker = createLocalAttachmentPicker({
            prompt: async () => undefined,
            read: async (path) => {
                reads.push(path)
                return new Uint8Array([1])
            },
            fileName: (path) => path,
        })

        // Act
        const pick = await picker()

        // Assert
        assert.equal(pick, undefined)
        assert.equal(reads.length, 0)
    })

    it("returns undefined for a blank path", async () => {
        // Arrange
        const reads: string[] = []
        const picker = createLocalAttachmentPicker({
            prompt: async () => "   ",
            read: async (path) => {
                reads.push(path)
                return new Uint8Array([1])
            },
            fileName: (path) => path,
        })

        // Act
        const pick = await picker()

        // Assert
        assert.equal(pick, undefined)
        assert.equal(reads.length, 0)
    })

    it("reads a trimmed path", async () => {
        // Arrange
        const reads: string[] = []
        const picker = createLocalAttachmentPicker({
            prompt: async () => "  /repo/notes.txt  ",
            read: async (path) => {
                reads.push(path)
                return new Uint8Array([104, 105])
            },
            fileName: (path) => path.split("/").pop() ?? "",
        })

        // Act
        const pick = await picker()

        // Assert
        assert.deepEqual(reads, ["/repo/notes.txt"])
        assert.deepEqual(pick, { file_name: "notes.txt", media_type: "text/plain", content: "aGk=" })
    })

    it("adds an attachment through the command", async () => {
        // Arrange
        const { api, calls, toasts } = fakeApi()
        const pick = { file_name: "a.txt", media_type: "text/plain", content: "aGk=" }

        // Act
        await addAttachment(api, { id: "T-0001" }, pick)

        // Assert
        assert.deepEqual(calls, [
            {
                method: "attach_file",
                params: { id: "T-0001", file_name: "a.txt", media_type: "text/plain", content: "aGk=" },
            },
        ])
        assert.deepEqual(toasts, [{ text: "T-0001 attachment added", variant: "success" }])
    })

    it("opens an attachment and reveals it", async () => {
        // Arrange
        const { api, calls, alerts } = fakeApi()
        api.call = async (method, params) => {
            calls.push({ method, params })
            return { content_base64: "aGk=" }
        }
        const revealed: AttachmentMetadata[] = []

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment, (item) => {
            revealed.push(item)
        })

        // Assert
        assert.deepEqual(calls, [{ method: "open_attachment", params: { id: "T-0001", attachment_id: "A-0001" } }])
        assert.deepEqual(revealed, [attachment])
        assert.equal(alerts.length, 0)
    })

    it("alerts metadata when no reveal host exists", async () => {
        // Arrange
        const { api, alerts } = fakeApi()
        api.call = async () => ({ content_base64: "aGk=" })

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        assert.equal(alerts.length, 1)
        assert.match(alerts[0].text, /bytes 4/)
    })

    it("alerts zero bytes for an empty open response", async () => {
        // Arrange
        const { api, alerts } = fakeApi()
        api.call = async () => undefined

        // Act
        await openAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        assert.equal(alerts.length, 1)
        assert.match(alerts[0].text, /bytes 0/)
    })

    it("does not remove when confirmation is declined", async () => {
        // Arrange
        const { api, calls, setConfirmed } = fakeApi()
        setConfirmed(false)

        // Act
        await removeAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        assert.equal(calls.length, 0)
    })

    it("removes an attachment after confirmation", async () => {
        // Arrange
        const { api, calls, toasts } = fakeApi()

        // Act
        await removeAttachment(api, { id: "T-0001" }, attachment)

        // Assert
        assert.deepEqual(calls, [{ method: "remove_attachment", params: { id: "T-0001", attachment_id: "A-0001" } }])
        assert.deepEqual(toasts, [{ text: "T-0001 attachment removed", variant: "success" }])
    })

    it("refreshes after a successful command", async () => {
        // Arrange
        const { api } = fakeApi()
        let refreshed = 0

        // Act
        await runAttachmentSafely(
            api,
            "add",
            async () => {},
            async () => {
                refreshed += 1
            },
        )

        // Assert
        assert.equal(refreshed, 1)
    })

    it("runs without a refresh port", async () => {
        // Arrange
        const { api, toasts } = fakeApi()
        let worked = 0

        // Act
        await runAttachmentSafely(api, "add", async () => {
            worked += 1
        })

        // Assert
        assert.equal(worked, 1)
        assert.equal(toasts.length, 0)
    })

    it("surfaces an Error from a command", async () => {
        // Arrange
        const { api, toasts } = fakeApi()

        // Act
        await runAttachmentSafely(api, "add", async () => {
            throw new Error("invalid_media_type")
        })

        // Assert
        assert.deepEqual(toasts, [{ text: "Attachment add failed: invalid_media_type", variant: "error" }])
    })

    it("surfaces a non-Error from a command", async () => {
        // Arrange
        const { api, toasts } = fakeApi()

        // Act
        await runAttachmentSafely(api, "add", async () => {
            throw "oversize"
        })

        // Assert
        assert.deepEqual(toasts, [{ text: "Attachment add failed: oversize", variant: "error" }])
    })

    it("no-ops add without a task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => null })

        // Act
        await actions.add({ file_name: "a.txt", media_type: "text/plain", content: "" })

        // Assert
        assert.equal(calls.length, 0)
    })

    it("no-ops open without a task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => null })

        // Act
        await actions.open(attachment)

        // Assert
        assert.equal(calls.length, 0)
    })

    it("no-ops remove without a task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => null })

        // Act
        await actions.remove(attachment)

        // Assert
        assert.equal(calls.length, 0)
    })

    it("runs add for the active task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => ({ id: "T-0001" }) })

        // Act
        await actions.add({ file_name: "a.txt", media_type: "text/plain", content: "" })

        // Assert
        assert.deepEqual(
            calls.map((call) => call.method),
            ["attach_file"],
        )
    })

    it("runs open for the active task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => ({ id: "T-0001" }) })

        // Act
        await actions.open(attachment)

        // Assert
        assert.deepEqual(
            calls.map((call) => call.method),
            ["open_attachment"],
        )
    })

    it("runs remove for the active task", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const actions = createAttachmentActions({ api, task: () => ({ id: "T-0001" }) })

        // Act
        await actions.remove(attachment)

        // Assert
        assert.deepEqual(
            calls.map((call) => call.method),
            ["remove_attachment"],
        )
    })

    it("reopens the detail after a command", async () => {
        // Arrange
        const detail = { id: "T-0001" }
        const opened: Array<{ id: string }> = []
        let refreshed = 0

        // Act
        await refreshDetailTask(
            () => ({ detail }),
            async () => {
                refreshed += 1
            },
            async (task) => {
                opened.push(task)
            },
        )()

        // Assert
        assert.deepEqual(opened, [detail])
        assert.equal(refreshed, 0)
    })

    it("refreshes the list when no detail is open", async () => {
        // Arrange
        const opened: Array<{ id: string }> = []
        let refreshed = 0

        // Act
        await refreshDetailTask(
            () => ({ detail: null }),
            async () => {
                refreshed += 1
            },
            async (task) => {
                opened.push(task)
            },
        )()

        // Assert
        assert.equal(refreshed, 1)
        assert.equal(opened.length, 0)
    })

    it("no-ops TUI attachment actions without an open detail", async () => {
        // Arrange
        const { api, calls } = fakeApi()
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
        assert.equal(calls.length, 0)
    })

    it("no-ops a TUI add when cancelled", async () => {
        // Arrange
        const { api, calls } = fakeApi()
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
        assert.equal(calls.length, 0)
    })

    it("surfaces a TUI picker read failure", async () => {
        // Arrange
        const { api, toasts } = fakeApi()
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => {
                throw new Error("missing_file")
            },
            reveal: () => {},
            refresh: async () => {},
        })

        // Act
        await handler("add")

        // Assert
        assert.deepEqual(toasts, [{ text: "Attachment add failed: missing_file", variant: "error" }])
    })

    it("adds a picked TUI attachment and refreshes", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        let refreshed = 0
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => ({ file_name: "a.txt", media_type: "text/plain", content: "" }),
            reveal: () => {},
            refresh: async () => {
                refreshed += 1
            },
        })

        // Act
        await handler("add")

        // Assert
        assert.deepEqual(
            calls.map((call) => call.method),
            ["attach_file"],
        )
        assert.equal(refreshed, 1)
    })

    it("no-ops TUI open without an attachment", async () => {
        // Arrange
        const { api, calls } = fakeApi()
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
        assert.equal(calls.length, 0)
    })

    it("opens a TUI attachment through the reveal host", async () => {
        // Arrange
        const { api, calls } = fakeApi()
        const revealed: AttachmentMetadata[] = []
        const handler = createTuiAttachmentHandler({
            api: () => api,
            state: () => ({ detail: { id: "T-0001" } }),
            pick: async () => undefined,
            reveal: (item) => {
                revealed.push(item)
            },
            refresh: async () => {},
        })

        // Act
        await handler("open", attachment)

        // Assert
        assert.deepEqual(
            calls.map((call) => call.method),
            ["open_attachment"],
        )
        assert.deepEqual(revealed, [attachment])
    })

    it("removes a TUI attachment after confirmation", async () => {
        // Arrange
        const { api, calls } = fakeApi()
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
        assert.deepEqual(
            calls.map((call) => call.method),
            ["remove_attachment"],
        )
    })
})
