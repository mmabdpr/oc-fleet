// Pure core use case for capturing a pasted or attached file from the
// OpenCode session and attaching it to the board through the existing
// attachment command port. The source port supplies attachment entries read
// from approved host session messages; the command port attaches the resolved
// bytes through the board's existing attachment handler. This module performs
// no I/O and never dereferences a source URI.

export type AttachmentSourceLocation = {
    readonly type?: string | null
    readonly uri?: string | null
}

export type AttachmentMention = {
    readonly text?: string | null
}

export type AttachmentSourceEntry = {
    readonly source?: AttachmentSourceLocation | null
    readonly data?: string | null
    readonly mime?: string | null
    readonly name?: string | null
    readonly mention?: AttachmentMention | null
}

export type AttachmentCaptureErrorCode =
    | "attachment_not_found"
    | "attachment_unavailable"
    | "attachment_source_not_approved"
    | "attachment_invalid"
    | "attachment_source_failed"
    | "attachment_command_failed"

export type AttachmentCaptureError = {
    readonly code: AttachmentCaptureErrorCode
    readonly message: string
}

export type CapturedAttachment = {
    readonly file_name: string
    readonly media_type: string
    readonly content_base64: string
}

export type ResolveAttachmentResult =
    | { readonly ok: true; readonly attachment: CapturedAttachment }
    | { readonly ok: false; readonly error: AttachmentCaptureError }

/** Narrow read port for approved attachment sources such as session messages. */
export type AttachmentSource = {
    read(): Promise<readonly AttachmentSourceEntry[]>
}

export type BoardAttachmentCommandInput = {
    readonly task_id: string
    readonly file_name: string
    readonly media_type: string
    readonly content_base64: string
}

/** Narrow write port over the existing board attachment command handler. */
export type BoardAttachmentCommand = {
    attachFile(input: BoardAttachmentCommandInput): Promise<{ readonly content?: string }>
}

export type CaptureAttachmentRequest = {
    readonly task_id: string
    readonly reference?: string
}

export type CaptureAttachmentResult =
    { readonly ok: true; readonly content: string } | { readonly ok: false; readonly error: AttachmentCaptureError }

function failure(
    code: AttachmentCaptureErrorCode,
    message: string,
): { readonly ok: false; readonly error: AttachmentCaptureError } {
    return { ok: false, error: { code, message } }
}

function normalizeMatchText(value: unknown): string {
    if (typeof value !== "string") return ""
    const trimmed = value.trim()
    return trimmed.startsWith("@") ? trimmed.slice(1) : trimmed
}

function matchesReference(entry: AttachmentSourceEntry, target: string): boolean {
    const name = normalizeMatchText(entry.name)
    const mention = normalizeMatchText(entry.mention?.text)
    return (name.length > 0 && name === target) || (mention.length > 0 && mention === target)
}

function isBase64(value: string): boolean {
    if (value.length % 4 !== 0) return false
    return /^[A-Za-z0-9+/]*={0,2}$/.test(value)
}

function validateAttachment(entry: AttachmentSourceEntry): ResolveAttachmentResult {
    const sourceType = entry.source?.type
    if (sourceType !== "inline" && sourceType !== "uri") {
        return failure(
            "attachment_source_not_approved",
            "attachment source is not an approved inline or embedded URI attachment",
        )
    }
    const rawData = typeof entry.data === "string" ? entry.data.trim() : ""
    if (rawData.length === 0) {
        return failure(
            "attachment_unavailable",
            "attachment has no embedded bytes in the session; it may have expired or been stored only as a path. Paste or attach the file again.",
        )
    }
    const content = rawData.replace(/\s+/g, "")
    if (!isBase64(content)) {
        return failure("attachment_invalid", "attachment data is not valid base64")
    }
    const mediaType = typeof entry.mime === "string" ? entry.mime.trim().toLowerCase() : ""
    if (mediaType.length === 0) {
        return failure("attachment_invalid", "attachment media type is missing")
    }
    const fileName = typeof entry.name === "string" && entry.name.trim().length > 0 ? entry.name.trim() : "attachment"
    return {
        ok: true,
        attachment: { file_name: fileName, media_type: mediaType, content_base64: content },
    }
}

/**
 * Resolve one attachment entry from approved session-message metadata. A
 * reference matches a filename or mention text with or without a leading `@`;
 * omitting the reference selects the most recent entry. Only inline sources
 * and URI sources with embedded bytes are accepted, so a URI path is never
 * opened to obtain content.
 */
export function resolveAttachment(
    entries: readonly AttachmentSourceEntry[],
    reference?: string,
): ResolveAttachmentResult {
    const target = reference === undefined ? "" : normalizeMatchText(reference)
    for (const entry of [...entries].reverse()) {
        if (target.length > 0 && !matchesReference(entry, target)) continue
        return validateAttachment(entry)
    }
    if (target.length > 0) {
        return failure("attachment_not_found", `no pasted or attached file matches "${target}" in the current session`)
    }
    return failure("attachment_not_found", "the current session has no pasted or attached files")
}

function errorText(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
}

/**
 * Capture one attachment from the approved source and attach it through the
 * board's existing attachment command port. Expected failures return a typed
 * error result so the caller can report them without aborting other work.
 */
export async function captureAttachment(
    source: AttachmentSource,
    command: BoardAttachmentCommand,
    request: CaptureAttachmentRequest,
): Promise<CaptureAttachmentResult> {
    const taskId = request.task_id.trim()
    if (taskId.length === 0) {
        return failure("attachment_invalid", "a task id is required to attach a captured file")
    }
    let entries: readonly AttachmentSourceEntry[]
    try {
        entries = await source.read()
    } catch {
        return failure("attachment_source_failed", "could not read pasted or attached files from the current session")
    }
    const resolved = resolveAttachment(entries, request.reference)
    if (!resolved.ok) return resolved
    try {
        const result = await command.attachFile({
            task_id: taskId,
            file_name: resolved.attachment.file_name,
            media_type: resolved.attachment.media_type,
            content_base64: resolved.attachment.content_base64,
        })
        return { ok: true, content: result.content ?? "" }
    } catch (error) {
        return failure(
            "attachment_command_failed",
            `could not attach ${resolved.attachment.file_name}: ${errorText(error)}`,
        )
    }
}
