import assert from "node:assert/strict"
import test from "node:test"
import type { AttachmentSourceEntry } from "../../src/attachment-capture.ts"
import { createSessionAttachmentSource, type SessionMessage, type SessionQuery } from "../../src/ports.ts"

// Boundary kind (R-0003): contract tests for the session attachment-source
// adapter. The production adapter is exercised through the narrow owned
// `SessionQuery` read port over a structural host fixture, so no unowned host
// types are mocked. These cases define the approved source boundary: only user
// message `files` entries are exposed, URI metadata is preserved without being
// opened, an empty session backs the missing-attachment failure double, and a
// host rejection propagates unchanged for the unreadable-session failure class.

type QueryCall = { readonly sessionID: string }

function userMessage(files?: readonly AttachmentSourceEntry[]): SessionMessage {
    return files === undefined ? { type: "user", text: "user message" } : { type: "user", text: "user message", files }
}

function fixture(messages: readonly SessionMessage[] | Error) {
    const calls: QueryCall[] = []
    const query: Pick<SessionQuery, "context"> = {
        context: async (sessionID) => {
            calls.push({ sessionID })
            if (messages instanceof Error) {
                throw messages
            }
            return messages
        },
    }
    return { source: createSessionAttachmentSource(query, "ses_current"), calls }
}

export function defineAttachmentSourceContracts(): void {
    test("attachment source contract: reads only user message files in order", async () => {
        // Arrange
        const inline: AttachmentSourceEntry = {
            data: "aGVsbG8=",
            mime: "image/png",
            source: { type: "inline" },
            name: "pasted-image-1.png",
        }
        const embeddedUri: AttachmentSourceEntry = {
            data: "dGVzdA==",
            mime: "text/plain",
            source: { type: "uri", uri: "file:///workspace/notes.txt" },
            name: "notes.txt",
        }
        const assistantFile: AttachmentSourceEntry = {
            data: "c2VjcmV0",
            mime: "text/plain",
            source: { type: "inline" },
            name: "assistant.txt",
        }
        const messages: readonly SessionMessage[] = [
            { type: "assistant", text: "ignored", files: [assistantFile] },
            userMessage(),
            userMessage([inline, embeddedUri]),
        ]
        const { source, calls } = fixture(messages)

        // Act
        const entries = await source.read()

        // Assert
        assert.deepEqual(entries, [inline, embeddedUri])
        assert.deepEqual(calls, [{ sessionID: "ses_current" }])
    })

    test("attachment source contract: preserves uri-only metadata without opening the path", async () => {
        // Arrange
        const expired: AttachmentSourceEntry = {
            mime: "image/png",
            source: { type: "uri", uri: "file:///workspace/expired.png" },
            name: "expired.png",
        }
        const { source } = fixture([userMessage([expired])])

        // Act
        const entries = await source.read()

        // Assert
        assert.deepEqual(entries, [expired])
        assert.equal(entries[0]?.data, undefined)
    })

    test("attachment source contract: empty context yields no attachments", async () => {
        // Arrange
        const { source } = fixture([])

        // Act
        const entries = await source.read()

        // Assert
        assert.deepEqual(entries, [])
    })

    test("attachment source contract: propagates the host context failure", async () => {
        // Arrange
        const { source } = fixture(new Error("context unavailable"))

        // Act
        const attempt = source.read()

        // Assert
        await assert.rejects(attempt, /context unavailable/)
    })
}
