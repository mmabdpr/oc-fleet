// Backup layout availability tests: backup tools stay available in a generic
// workspace without project-specific configuration.
import assert from "node:assert/strict"
import test from "node:test"
import { flush, harness, sessionInfo } from "./support/server-boundary.ts"

test("backup tools are available in a generic workspace with no project-specific configuration", async () => {
    // Boundary kind (R-0003): contract test pinning layout-independent backup availability.
    // Arrange
    const genericRoot = "/workspace/generic-app"
    const sessionId = "ses_generic"
    const h = await harness({ root: genericRoot, canonical: genericRoot })
    try {
        h.behavior.get = async (sessionID) => sessionInfo(sessionID, { location: { directory: genericRoot } })
        h.setEngine("tool", () => ({
            content: '{"status":{"manifest":"valid","checksums":"valid","attachments":"none"}}',
        }))
        const exportRegistration = h.tool("fleet_export")
        const importRegistration = h.tool("fleet_import")

        // Act
        const result = await h
            .tool("fleet_import")
            .execute({ archive: "/workspace/imports/backup.zip", verify_only: true }, { sessionID: sessionId })

        // Assert
        assert.deepEqual(Object.keys(exportRegistration.input.properties), ["archive", "include_config"])
        assert.deepEqual(Object.keys(importRegistration.input.properties), ["archive", "replace", "verify_only"])
        assert.equal(result.content, '{"status":{"manifest":"valid","checksums":"valid","attachments":"none"}}')
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, genericRoot)
        assert.deepEqual(call?.params, {
            name: "fleet_import",
            input: { archive: "/workspace/imports/backup.zip", verify_only: true },
            session: sessionId,
        })
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})
