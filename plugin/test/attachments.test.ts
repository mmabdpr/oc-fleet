// Contract tests: the four attachment tools are registered with narrow inputs
// and send a typed `tool` request the engine board API understands. The fake
// engine below implements the attachment RPC contract so add/list/open/remove
// round-trip without touching a real board database.
import assert from "node:assert/strict"
import test from "node:test"
import { flush, harness } from "./support/server-boundary.ts"
import type { EngineHandler } from "./support/server-boundary.ts"

type StoredAttachment = {
    id: string
    task_id: string
    original_file_name: string
    display_name: string
    media_type: string
    byte_size: number
    sha256: string
    created_at: string
    storage_path: string
}

function attachmentBackend() {
    let sequence = 0
    const attachments = new Map<string, StoredAttachment>()
    const files = new Map<string, string>()

    function seed(taskId: string, fileName: string, mediaType: string, content: string): StoredAttachment {
        sequence += 1
        const id = `A-${sequence}`
        const attachment: StoredAttachment = {
            id,
            task_id: taskId,
            original_file_name: fileName,
            display_name: fileName,
            media_type: mediaType,
            byte_size: Buffer.from(content, "base64").length,
            sha256: "sha",
            created_at: "2026-01-01T00:00:00Z",
            storage_path: `.fleet/attachments/${taskId}/${id}`,
        }
        attachments.set(id, attachment)
        files.set(id, content)
        return attachment
    }

    const handler: EngineHandler = (params) => {
        const name = String(params.name)
        const input = (params.input ?? {}) as Record<string, unknown>
        const taskId = String(input.id)
        switch (name) {
            case "fleet_attach_file": {
                const attachment = seed(
                    taskId,
                    String(input.file_name),
                    String(input.media_type),
                    String(input.content),
                )
                return { content: JSON.stringify(attachment) }
            }
            case "fleet_attachments":
                return {
                    content: JSON.stringify(
                        [...attachments.values()].filter((attachment) => attachment.task_id === taskId),
                    ),
                }
            case "fleet_open_attachment": {
                const id = String(input.attachment_id)
                return {
                    content: JSON.stringify({
                        attachment: attachments.get(id),
                        content_base64: files.get(id),
                    }),
                }
            }
            case "fleet_remove_attachment": {
                const id = String(input.attachment_id)
                attachments.delete(id)
                files.delete(id)
                return { content: JSON.stringify({ removed: true, task_id: taskId, attachment_id: id }) }
            }
            default:
                throw new Error(`unexpected attachment tool ${name}`)
        }
    }

    return { handler, seed, attachments, files }
}

test("attachment tools are registered without overloading fleet_attach", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const session = h.tool("fleet_attach")
        const attachFile = h.tool("fleet_attach_file")
        const list = h.tool("fleet_attachments")
        const open = h.tool("fleet_open_attachment")
        const remove = h.tool("fleet_remove_attachment")

        // Assert
        assert.deepEqual(session.input.required, ["id", "session"])
        assert.equal(session.input.properties.content, undefined)
        assert.deepEqual(attachFile.input.required, ["id", "file_name", "media_type", "content"])
        assert.deepEqual(list.input.required, ["id"])
        assert.deepEqual(open.input.required, ["id", "attachment_id"])
        assert.deepEqual(remove.input.required, ["id", "attachment_id"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_attach_file sends base64 content and stores the attachment", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const content = Buffer.from("hello").toString("base64")
    try {
        // Act
        const result = await h
            .tool("fleet_attach_file")
            .execute(
                { id: "T-1", file_name: "notes.txt", media_type: "text/plain", content },
                { sessionID: "ses_worker" },
            )

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.name, "fleet_attach_file")
        assert.deepEqual(call?.params.input, {
            id: "T-1",
            file_name: "notes.txt",
            media_type: "text/plain",
            content,
        })
        const attachment = JSON.parse(result.content) as StoredAttachment
        assert.equal(attachment.original_file_name, "notes.txt")
        assert.equal(backend.files.get(attachment.id), content)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_attachments lists metadata for the requested task", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    backend.seed("T-1", "notes.txt", "text/plain", Buffer.from("hello").toString("base64"))
    try {
        // Act
        const result = await h.tool("fleet_attachments").execute({ id: "T-1" }, { sessionID: "ses_worker" })

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.name, "fleet_attachments")
        assert.deepEqual(call?.params.input, { id: "T-1" })
        const listed = JSON.parse(result.content) as StoredAttachment[]
        assert.equal(listed.length, 1)
        assert.equal(listed[0]?.original_file_name, "notes.txt")
        assert.equal(listed[0]?.media_type, "text/plain")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_open_attachment returns metadata with the stored bytes", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const content = Buffer.from("hello").toString("base64")
    const attachment = backend.seed("T-1", "notes.txt", "text/plain", content)
    try {
        // Act
        const result = await h
            .tool("fleet_open_attachment")
            .execute({ id: "T-1", attachment_id: attachment.id }, { sessionID: "ses_worker" })

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.name, "fleet_open_attachment")
        const opened = JSON.parse(result.content) as {
            attachment: StoredAttachment
            content_base64: string
        }
        assert.equal(opened.attachment.id, attachment.id)
        assert.equal(opened.content_base64, content)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_remove_attachment removes the requested attachment", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const attachment = backend.seed("T-1", "notes.txt", "text/plain", Buffer.from("hello").toString("base64"))
    try {
        // Act
        const result = await h
            .tool("fleet_remove_attachment")
            .execute({ id: "T-1", attachment_id: attachment.id }, { sessionID: "ses_worker" })

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.name, "fleet_remove_attachment")
        assert.deepEqual(JSON.parse(result.content), {
            removed: true,
            task_id: "T-1",
            attachment_id: attachment.id,
        })
        assert.equal(backend.files.has(attachment.id), false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_attach still records only the session id", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const result = await h
            .tool("fleet_attach")
            .execute({ id: "T-1", session: "ses_worker" }, { sessionID: "ses_worker" })

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.name, "fleet_attach")
        assert.deepEqual(call?.params.input, { id: "T-1", session: "ses_worker" })
        assert.equal(result.content, "tool output")
    } finally {
        h.runCleanup()
        await flush()
    }
})
