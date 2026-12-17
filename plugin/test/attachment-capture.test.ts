// Boundary kinds (R-0003):
// - State-based unit tests for source resolution, validation, and error mapping
//   in the pure attachment-capture module.
// - Collaboration tests for the capture flow through the owned narrow
//   AttachmentSource and BoardAttachmentCommand ports. Failure doubles:
//   `missingAttachmentSource` (no attachments; backed by the contract empty
//   context case), `expiredAttachmentSource` (uri-only metadata without bytes;
//   backed by the contract uri-only case), `unreadableAttachmentSource` (source
//   rejection; backed by the contract host failure case), and
//   `rejectingBoardAttachmentCommand` (board command rejection).
// - Contract tests for the session attachment-source adapter are imported from
//   ./contracts/attachment-source.ts.
import assert from "node:assert/strict"
import test from "node:test"
import {
    captureAttachment,
    resolveAttachment,
    type AttachmentSource,
    type AttachmentSourceEntry,
    type BoardAttachmentCommand,
    type BoardAttachmentCommandInput,
} from "../src/attachment-capture.ts"
import { defineAttachmentSourceContracts } from "./contracts/attachment-source.ts"

const PNG_BASE64 = Buffer.from("png-bytes").toString("base64")

function inlineEntry(overrides: Partial<AttachmentSourceEntry> = {}): AttachmentSourceEntry {
    return {
        data: PNG_BASE64,
        mime: "image/png",
        source: { type: "inline" },
        name: "pasted-image-1.png",
        ...overrides,
    }
}

function sourceWith(entries: readonly AttachmentSourceEntry[]): AttachmentSource {
    return { read: async () => entries }
}

// Missing-attachment failure double: an approved source that returns no files.
function missingAttachmentSource(): AttachmentSource {
    return sourceWith([])
}

// Expired-attachment failure double: an approved source exposing only uri
// metadata with no embedded bytes, mirroring the contract uri-only case.
function expiredAttachmentSource(): AttachmentSource {
    return sourceWith([
        {
            mime: "image/png",
            source: { type: "uri", uri: "file:///workspace/expired.png" },
            name: "expired.png",
        },
    ])
}

// Unreadable-session failure double: the source rejects, mirroring the
// contract host context failure case.
function unreadableAttachmentSource(): AttachmentSource {
    return {
        read: async () => {
            throw new Error("session context unavailable")
        },
    }
}

function recordingAttachmentCommand(result: { readonly content?: string } = { content: "stored" }) {
    const calls: BoardAttachmentCommandInput[] = []
    const command: BoardAttachmentCommand = {
        attachFile: async (input) => {
            calls.push(input)
            return result
        },
    }
    return { command, calls }
}

// Board command failure double: the existing attachment command rejects. It is
// backed by the server contract case "fleet_capture_attachment surfaces a board
// command failure as a structured error".
function rejectingBoardAttachmentCommand(error: unknown): BoardAttachmentCommand {
    return {
        attachFile: async () => {
            throw error
        },
    }
}

defineAttachmentSourceContracts()

// ---------------------------------------------------------------------------
// State-based unit tests: resolution, validation, and error mapping
// ---------------------------------------------------------------------------

test("resolveAttachment selects the most recent attachment when reference is omitted", () => {
    // Arrange
    const older = inlineEntry({ data: Buffer.from("older").toString("base64"), name: "older.png" })
    const newer = inlineEntry({ data: Buffer.from("newer").toString("base64"), name: "newer.png" })

    // Act
    const result = resolveAttachment([older, newer])

    // Assert
    assert.deepEqual(result, {
        ok: true,
        attachment: {
            file_name: "newer.png",
            media_type: "image/png",
            content_base64: Buffer.from("newer").toString("base64"),
        },
    })
})

test("resolveAttachment treats a blank reference as omitted", () => {
    // Arrange
    const entry = inlineEntry()

    // Act
    const result = resolveAttachment([entry], "   ")

    // Assert
    assert.equal(result.ok, true)
})

test("resolveAttachment matches a mention or filename reference with or without @", () => {
    // Arrange
    const entries = [
        inlineEntry({ name: "first.png", mention: { text: "@first.png" } }),
        inlineEntry({ name: "second.png", data: Buffer.from("second").toString("base64") }),
    ]

    // Act
    const result = resolveAttachment(entries, "@second.png")

    // Assert
    assert.equal(result.ok, true)
    if (result.ok) {
        assert.equal(result.attachment.file_name, "second.png")
    }
})

test("resolveAttachment matches mention text when it differs from the filename", () => {
    // Arrange
    const entry = inlineEntry({
        name: "clipboard",
        data: Buffer.from("clipboard-bytes").toString("base64"),
        mention: { text: "[Image 1]" },
    })

    // Act
    const result = resolveAttachment([entry], "[Image 1]")

    // Assert
    assert.equal(result.ok, true)
    if (result.ok) {
        assert.equal(result.attachment.file_name, "clipboard")
    }
})

test("resolveAttachment skips non-matching newer entries and finds an older reference", () => {
    // Arrange
    const older = inlineEntry({ name: "wanted.png", mention: { text: "@wanted.png" } })
    const newer = inlineEntry({ name: "other.png", mention: { text: "@other.png" } })

    // Act
    const result = resolveAttachment([older, newer], "wanted.png")

    // Assert
    assert.equal(result.ok, true)
})

test("resolveAttachment uses embedded bytes from an approved uri source without opening the path", () => {
    // Arrange
    const entry = inlineEntry({
        source: { type: "uri", uri: "file:///workspace/secret-path.png" },
        data: Buffer.from("embedded").toString("base64"),
    })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.deepEqual(result, {
        ok: true,
        attachment: {
            file_name: "pasted-image-1.png",
            media_type: "image/png",
            content_base64: Buffer.from("embedded").toString("base64"),
        },
    })
})

test("resolveAttachment normalizes embedded base64 whitespace, media type case, and filename spacing", () => {
    // Arrange
    const entry = inlineEntry({
        data: "  aGVs\nbG8=  ",
        mime: "  IMAGE/PNG  ",
        name: "  screenshot.png  ",
    })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.deepEqual(result, {
        ok: true,
        attachment: {
            file_name: "screenshot.png",
            media_type: "image/png",
            content_base64: "aGVsbG8=",
        },
    })
})

test("resolveAttachment falls back to the attachment filename when the entry has no name", () => {
    // Arrange
    const entry = inlineEntry({ name: undefined })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, true)
    if (result.ok) {
        assert.equal(result.attachment.file_name, "attachment")
    }
})

test("resolveAttachment falls back to the attachment filename when the entry name is blank", () => {
    // Arrange
    const entry = inlineEntry({ name: "   " })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, true)
    if (result.ok) {
        assert.equal(result.attachment.file_name, "attachment")
    }
})

test("resolveAttachment rejects an entry without an approved source", () => {
    // Arrange
    const entry = inlineEntry({ source: undefined })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_source_not_approved",
            message: "attachment source is not an approved inline or embedded URI attachment",
        },
    })
})

test("resolveAttachment rejects a path source without echoing its uri", () => {
    // Arrange
    const entry = inlineEntry({ source: { type: "path", uri: "file:///private/token.txt" } })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_source_not_approved")
        assert.equal(result.error.message.includes("token.txt"), false)
    }
})

test("resolveAttachment rejects a uri-only attachment as unavailable", () => {
    // Arrange
    const entry = inlineEntry({ source: { type: "uri", uri: "file:///tmp/expired.png" }, data: undefined })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_unavailable")
        assert.match(result.error.message, /expired or been stored only as a path/)
    }
})

test("resolveAttachment rejects an attachment with blank embedded data", () => {
    // Arrange
    const entry = inlineEntry({ data: " \n " })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_unavailable")
    }
})

test("resolveAttachment rejects malformed base64 with an invalid length", () => {
    // Arrange
    const entry = inlineEntry({ data: "abc" })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: { code: "attachment_invalid", message: "attachment data is not valid base64" },
    })
})

test("resolveAttachment rejects malformed base64 with invalid characters", () => {
    // Arrange
    const entry = inlineEntry({ data: "!!!!" })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_invalid")
    }
})

test("resolveAttachment rejects an attachment with a missing media type", () => {
    // Arrange
    const entry = inlineEntry({ mime: undefined })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: { code: "attachment_invalid", message: "attachment media type is missing" },
    })
})

test("resolveAttachment rejects an attachment with a blank media type", () => {
    // Arrange
    const entry = inlineEntry({ mime: "   " })

    // Act
    const result = resolveAttachment([entry])

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_invalid")
    }
})

test("resolveAttachment reports no match for an unknown reference", () => {
    // Arrange
    const nameOnly = inlineEntry({ name: "known.png", mention: undefined })
    const mentionOnly = inlineEntry({ name: undefined, mention: { text: "[Image 1]" } })

    // Act
    const result = resolveAttachment([nameOnly, mentionOnly], "missing.png")

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_not_found",
            message: 'no pasted or attached file matches "missing.png" in the current session',
        },
    })
})

test("resolveAttachment reports no attachments when the session has none", () => {
    // Arrange
    const entries: readonly AttachmentSourceEntry[] = []

    // Act
    const result = resolveAttachment(entries)

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_not_found",
            message: "the current session has no pasted or attached files",
        },
    })
})

// ---------------------------------------------------------------------------
// Collaboration tests: capture flow through owned narrow ports
// ---------------------------------------------------------------------------

test("captureAttachment resolves an approved attachment and sends exact metadata to the board command", async () => {
    // Arrange
    const source = sourceWith([
        inlineEntry({
            name: "pasted-image-1.png",
            data: `  ${PNG_BASE64}  `,
            mime: "IMAGE/PNG",
            mention: { text: "@pasted-image-1.png" },
        }),
    ])
    const recorder = recordingAttachmentCommand({ content: '{"id":"A-1"}' })

    // Act
    const result = await captureAttachment(source, recorder.command, {
        task_id: " T-1 ",
        reference: "@pasted-image-1.png",
    })

    // Assert
    assert.deepEqual(result, { ok: true, content: '{"id":"A-1"}' })
    assert.deepEqual(recorder.calls, [
        {
            task_id: "T-1",
            file_name: "pasted-image-1.png",
            media_type: "image/png",
            content_base64: PNG_BASE64,
        },
    ])
})

test("captureAttachment returns an empty content string when the board command omits content", async () => {
    // Arrange
    const source = sourceWith([inlineEntry()])
    const recorder = recordingAttachmentCommand({})

    // Act
    const result = await captureAttachment(source, recorder.command, { task_id: "T-1" })

    // Assert
    assert.deepEqual(result, { ok: true, content: "" })
})

test("captureAttachment rejects a blank task id before reading or writing", async () => {
    // Arrange
    const source = sourceWith([inlineEntry()])
    const recorder = recordingAttachmentCommand()

    // Act
    const result = await captureAttachment(source, recorder.command, { task_id: "   " })

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: { code: "attachment_invalid", message: "a task id is required to attach a captured file" },
    })
    assert.deepEqual(recorder.calls, [])
})

test("captureAttachment reports a missing attachment clearly without calling the board command", async () => {
    // Arrange
    const source = missingAttachmentSource()
    const recorder = recordingAttachmentCommand()

    // Act
    const result = await captureAttachment(source, recorder.command, { task_id: "T-1" })

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_not_found")
    }
    assert.deepEqual(recorder.calls, [])
})

test("captureAttachment reports an expired uri-only attachment clearly without calling the board command", async () => {
    // Arrange
    const source = expiredAttachmentSource()
    const recorder = recordingAttachmentCommand()

    // Act
    const result = await captureAttachment(source, recorder.command, {
        task_id: "T-1",
        reference: "expired.png",
    })

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_unavailable")
    }
    assert.deepEqual(recorder.calls, [])
})

test("captureAttachment reports an unreadable session source without calling the board command", async () => {
    // Arrange
    const source = unreadableAttachmentSource()
    const recorder = recordingAttachmentCommand()

    // Act
    const result = await captureAttachment(source, recorder.command, { task_id: "T-1" })

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_source_failed",
            message: "could not read pasted or attached files from the current session",
        },
    })
    assert.deepEqual(recorder.calls, [])
})

test("captureAttachment propagates a resolution failure without calling the board command", async () => {
    // Arrange
    const source = sourceWith([inlineEntry({ name: "present.png" })])
    const recorder = recordingAttachmentCommand()

    // Act
    const result = await captureAttachment(source, recorder.command, {
        task_id: "T-1",
        reference: "absent.png",
    })

    // Assert
    assert.equal(result.ok, false)
    if (!result.ok) {
        assert.equal(result.error.code, "attachment_not_found")
    }
    assert.deepEqual(recorder.calls, [])
})

test("captureAttachment maps a board command Error rejection to a clear failure", async () => {
    // Arrange
    const source = sourceWith([inlineEntry({ name: "shot.png" })])
    const command = rejectingBoardAttachmentCommand(new Error("unknown task T-1"))

    // Act
    const result = await captureAttachment(source, command, { task_id: "T-1" })

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_command_failed",
            message: "could not attach shot.png: unknown task T-1",
        },
    })
})

test("captureAttachment maps a non-Error board command rejection to a clear failure", async () => {
    // Arrange
    const source = sourceWith([inlineEntry({ name: "shot.png" })])
    const command = rejectingBoardAttachmentCommand("storage full")

    // Act
    const result = await captureAttachment(source, command, { task_id: "T-1" })

    // Assert
    assert.deepEqual(result, {
        ok: false,
        error: {
            code: "attachment_command_failed",
            message: "could not attach shot.png: storage full",
        },
    })
})
