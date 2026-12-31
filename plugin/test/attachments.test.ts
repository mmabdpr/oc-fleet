// Contract tests: the attachment tools are registered with narrow inputs and
// send a typed `tool` request the engine board API understands. The fake
// engine below implements the attachment RPC contract so add/list/open/remove
// round-trip without touching a real board database. Capture contract tests
// prove a pasted session attachment reaches the existing attach_file command
// path with exact bytes and metadata, and that missing, expired, unreadable, or
// unapproved sources fail clearly without host or board-store writes.
import assert from "node:assert/strict"
import test from "node:test"
import { ROOT, flush, harness } from "./support/server-boundary.ts"
import type { EngineHandler } from "./support/server-boundary.ts"

type Harness = Awaited<ReturnType<typeof harness>>

function assertNoHostMutations(h: Harness): void {
    assert.deepEqual(h.storage.sets, [])
    assert.deepEqual(h.storage.removes, [])
    assert.deepEqual(h.sessionCalls.switchAgent, [])
    assert.deepEqual(h.sessionCalls.update, [])
    assert.deepEqual(h.sessionCalls.remove, [])
    assert.deepEqual(h.sessionCalls.compact, [])
    assert.deepEqual(h.sessionCalls.wait, [])
    assert.deepEqual(h.sessionCalls.create, [])
    assert.deepEqual(h.sessionCalls.interrupt, [])
    assert.deepEqual(h.sessionCalls.prompt, [])
}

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
                if (typeof input.receipt_id === "string") {
                    const attachment = seed(
                        taskId,
                        "after-panel.png",
                        "image/png",
                        Buffer.from("receipt").toString("base64"),
                    )
                    return { content: JSON.stringify([attachment]) }
                }
                const attachment = seed(
                    taskId,
                    String(input.file_name),
                    String(input.media_type),
                    typeof input.content === "string" ? input.content : "",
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
        assert.deepEqual(attachFile.input.required, ["id"])
        assert.equal(attachFile.input.additionalProperties, false)
        assert.ok("receipt_id" in attachFile.input.properties)
        assert.ok("path" in attachFile.input.properties)
        assert.ok("label" in attachFile.input.properties)
        assert.deepEqual(list.input.required, ["id"])
        assert.deepEqual(open.input.required, ["id", "attachment_id"])
        assert.deepEqual(remove.input.required, ["id", "attachment_id"])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_attach_file forwards receipt_id unchanged without media_type", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    try {
        // Act
        const result = await h
            .tool("fleet_attach_file")
            .execute({ id: "T-1", receipt_id: "run_1-A" }, { sessionID: "ses_worker" })

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.params.name, "fleet_attach_file")
        assert.deepEqual(call?.params.input, { id: "T-1", receipt_id: "run_1-A" })
        assert.equal(call?.params.session, "ses_worker")
        const attachments = JSON.parse(result.content) as StoredAttachment[]
        assert.equal(attachments.length, 1)
        assert.equal(attachments[0]?.media_type, "image/png")
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_attach_file rejects extra fields, null, malformed, and missing receipt inputs before calling the engine", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const invalidInputs: unknown[] = [
        { id: "T-1", receipt_id: "run-1", media_type: "image/png" },
        { id: "T-1", receipt_id: "run-1", file_name: "shot.png" },
        { id: "T-1", receipt_id: "run-1", path: "shot.png" },
        { id: "T-1", receipt_id: "run-1", content: "aGk=" },
        { id: "T-1", receipt_id: "run-1", session: "ses_worker" },
        { id: "T-1", receipt_id: null },
        { id: "T-1", receipt_id: "" },
        { id: "T-1", receipt_id: "   " },
        { id: "T-1", receipt_id: 7 },
        { id: "T-1", receipt_id: "run-1", extra: true },
        { receipt_id: "run-1" },
        { receipt_id: "run-1", extra: true },
        { id: null, receipt_id: "run-1" },
        { id: "", receipt_id: "run-1" },
        { id: "   ", receipt_id: "run-1" },
        { id: 7, receipt_id: "run-1" },
    ]
    try {
        // Act
        const results = await Promise.all(
            invalidInputs.map((input) => h.tool("fleet_attach_file").execute(input, { sessionID: "ses_worker" })),
        )

        // Assert
        for (const result of results) {
            assert.equal(result.content.startsWith("fleet error:"), true)
            assert.match(result.content, /receipt_id|id/)
        }
        assert.equal(h.engineCalls.length, 0)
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

test("fleet_attach_file forwards a worktree path and label without inline content", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    try {
        // Act
        await h
            .tool("fleet_attach_file")
            .execute(
                { id: "T-1", media_type: "image/png", path: "shots/after.png", label: "after.png" },
                { sessionID: "ses_worker" },
            )

        // Assert
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.deepEqual(call?.params.input, {
            id: "T-1",
            media_type: "image/png",
            path: "shots/after.png",
            label: "after.png",
        })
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

test("fleet_capture_attachment is registered with a required task id and optional reference", async () => {
    // Arrange
    const h = await harness()
    try {
        // Act
        const capture = h.tool("fleet_capture_attachment")

        // Assert
        assert.deepEqual(capture.input.required, ["id"])
        assert.deepEqual(capture.input.properties, {
            id: { type: "string" },
            reference: { type: "string" },
        })
        assert.equal(capture.input.additionalProperties, false)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("capture guardrail: user-message bytes attach through the existing attach_file command in a generic workspace with no direct writes", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const content = Buffer.from("pasted screenshot").toString("base64")
    const decoy = Buffer.from("assistant decoy").toString("base64")
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@pasted-image-1.png",
            files: [
                {
                    data: content,
                    mime: "image/png",
                    source: { type: "inline" },
                    name: "pasted-image-1.png",
                    mention: { text: "@pasted-image-1.png" },
                },
            ],
        },
        {
            type: "assistant",
            text: "ignored assistant file",
            files: [
                {
                    data: decoy,
                    mime: "image/png",
                    source: { type: "inline" },
                    name: "pasted-image-1.png",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h
            .tool("fleet_capture_attachment")
            .execute({ id: "T-1", reference: "@pasted-image-1.png" }, { sessionID: "ses_main" })

        // Assert
        assert.equal(h.engineCalls.length, 1)
        const call = h.engineCalls[0]
        assert.equal(call?.method, "tool")
        assert.equal(call?.root, ROOT)
        assert.deepEqual(call?.params, {
            name: "fleet_attach_file",
            input: {
                id: "T-1",
                file_name: "pasted-image-1.png",
                media_type: "image/png",
                content,
            },
            session: "ses_main",
        })
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
        const attachment = JSON.parse(result.content) as StoredAttachment
        assert.equal(attachment.original_file_name, "pasted-image-1.png")
        assert.equal(attachment.media_type, "image/png")
        assert.equal(attachment.byte_size, Buffer.from("pasted screenshot").length)
        assert.equal(backend.files.get(attachment.id), content)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment attaches the most recent user attachment when reference is omitted", async () => {
    // Arrange
    const h = await harness()
    const backend = attachmentBackend()
    h.setEngine("tool", backend.handler)
    const imageBytes = Buffer.from("older image").toString("base64")
    const fileBytes = Buffer.from("newer notes").toString("base64")
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@older.png",
            files: [
                {
                    data: imageBytes,
                    mime: "image/png",
                    source: { type: "inline" },
                    name: "older.png",
                },
            ],
        },
        {
            type: "user",
            text: "@notes.txt",
            files: [
                {
                    data: fileBytes,
                    mime: "TEXT/PLAIN",
                    source: { type: "uri", uri: "file:///workspace/notes.txt" },
                    name: "notes.txt",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h.tool("fleet_capture_attachment").execute({ id: "T-2" }, { sessionID: "ses_main" })

        // Assert
        const call = h.engineCalls.find((entry) => entry.method === "tool")
        assert.deepEqual(call?.params, {
            name: "fleet_attach_file",
            input: {
                id: "T-2",
                file_name: "notes.txt",
                media_type: "text/plain",
                content: fileBytes,
            },
            session: "ses_main",
        })
        assertNoHostMutations(h)
        const attachment = JSON.parse(result.content) as StoredAttachment
        assert.equal(attachment.original_file_name, "notes.txt")
        assert.equal(attachment.media_type, "text/plain")
        assert.equal(backend.files.get(attachment.id), fileBytes)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment reports an unknown reference clearly without calling the board command", async () => {
    // Arrange
    const h = await harness()
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@present.png",
            files: [
                {
                    data: Buffer.from("present").toString("base64"),
                    mime: "image/png",
                    source: { type: "inline" },
                    name: "present.png",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h
            .tool("fleet_capture_attachment")
            .execute({ id: "T-1", reference: "@missing.png" }, { sessionID: "ses_main" })

        // Assert
        assert.equal(result.content.startsWith("fleet error:"), false)
        assert.deepEqual(JSON.parse(result.content), {
            ok: false,
            error: {
                code: "attachment_not_found",
                message: 'no pasted or attached file matches "missing.png" in the current session',
            },
        })
        assert.equal(h.engineCalls.length, 0)
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment reports an expired uri-only attachment without leaking the path", async () => {
    // Arrange
    const h = await harness()
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@expired.png",
            files: [
                {
                    mime: "image/png",
                    source: { type: "uri", uri: "file:///workspace/private/expired.png" },
                    name: "expired.png",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h
            .tool("fleet_capture_attachment")
            .execute({ id: "T-1", reference: "expired.png" }, { sessionID: "ses_main" })

        // Assert
        const body = JSON.parse(result.content) as {
            ok: false
            error: { code: string; message: string }
        }
        assert.equal(result.content.startsWith("fleet error:"), false)
        assert.equal(body.ok, false)
        assert.equal(body.error.code, "attachment_unavailable")
        assert.match(body.error.message, /expired or been stored only as a path/)
        assert.equal(body.error.message.includes("file:///"), false)
        assert.equal(h.engineCalls.length, 0)
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment rejects an unapproved path source without reading it", async () => {
    // Arrange
    const h = await harness()
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@secret.png",
            files: [
                {
                    data: Buffer.from("secret").toString("base64"),
                    mime: "image/png",
                    source: { type: "path", uri: "file:///workspace/secret.png" },
                    name: "secret.png",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h
            .tool("fleet_capture_attachment")
            .execute({ id: "T-1", reference: "secret.png" }, { sessionID: "ses_main" })

        // Assert
        const body = JSON.parse(result.content) as {
            ok: false
            error: { code: string; message: string }
        }
        assert.equal(body.error.code, "attachment_source_not_approved")
        assert.equal(body.error.message.includes("secret.png"), false)
        assert.equal(h.engineCalls.length, 0)
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment rejects a missing task id before reading session context", async () => {
    // Arrange
    const h = await harness()
    h.behavior.context = async () => {
        throw new Error("context must not be read")
    }
    try {
        // Act
        const result = await h.tool("fleet_capture_attachment").execute({}, { sessionID: "ses_main" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            ok: false,
            error: { code: "attachment_invalid", message: "a task id is required to attach a captured file" },
        })
        assert.deepEqual(h.sessionCalls.context, [])
        assert.equal(h.engineCalls.length, 0)
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment reports a session context failure without calling the board command", async () => {
    // Arrange
    const h = await harness()
    h.behavior.context = async () => {
        throw new Error("context read failed")
    }
    try {
        // Act
        const result = await h.tool("fleet_capture_attachment").execute({ id: "T-1" }, { sessionID: "ses_main" })

        // Assert
        assert.deepEqual(JSON.parse(result.content), {
            ok: false,
            error: {
                code: "attachment_source_failed",
                message: "could not read pasted or attached files from the current session",
            },
        })
        assert.equal(h.engineCalls.length, 0)
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("fleet_capture_attachment surfaces a board command failure as a structured error", async () => {
    // Arrange
    const h = await harness()
    h.setEngine("tool", () => {
        throw new Error("board unavailable")
    })
    const content = Buffer.from("pasted image").toString("base64")
    h.behavior.context = async () => [
        {
            type: "user",
            text: "@shot.png",
            files: [
                {
                    data: content,
                    mime: "image/png",
                    source: { type: "inline" },
                    name: "shot.png",
                },
            ],
        },
    ]
    try {
        // Act
        const result = await h
            .tool("fleet_capture_attachment")
            .execute({ id: "T-1", reference: "@shot.png" }, { sessionID: "ses_main" })

        // Assert
        const body = JSON.parse(result.content) as {
            ok: false
            error: { code: string; message: string }
        }
        assert.equal(result.content.startsWith("fleet error:"), false)
        assert.equal(body.error.code, "attachment_command_failed")
        assert.equal(body.error.message, "could not attach shot.png: board unavailable")
        assert.equal(h.engineCalls.length, 1)
        const call = h.engineCalls[0]
        assert.equal(call?.method, "tool")
        assert.deepEqual(call?.params, {
            name: "fleet_attach_file",
            input: { id: "T-1", file_name: "shot.png", media_type: "image/png", content },
            session: "ses_main",
        })
        assert.deepEqual(h.sessionCalls.context, ["ses_main"])
        assertNoHostMutations(h)
    } finally {
        h.runCleanup()
        await flush()
    }
})
