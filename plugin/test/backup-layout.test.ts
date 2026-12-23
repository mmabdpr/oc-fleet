// Backup layout availability tests: backup tools and the board GUI stay
// available in a generic workspace without project-specific configuration and
// in an Inbox-routed session that has no shell tab.
import assert from "node:assert/strict"
import test from "node:test"
import type { GuiSession, SetupPorts, ToastVariant } from "../src/gui-controller.ts"
import { createSetupController } from "../src/gui-controller.ts"
import { flush, harness, sessionInfo } from "./support/server-boundary.ts"

async function settle(): Promise<void> {
    for (let turn = 0; turn < 5; turn += 1) await Promise.resolve()
}

test("backup tools are available in a generic workspace with no project-specific configuration", async () => {
    // Boundary kind (R-0003): contract test pinning layout-independent backup availability.
    // Arrange
    const genericRoot = "/workspace/generic-app"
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
            .execute({ archive: "/workspace/imports/backup.zip", verify_only: true }, { sessionID: "ses_inbox" })

        // Assert
        assert.deepEqual(Object.keys(exportRegistration.input.properties), ["archive", "include_config"])
        assert.deepEqual(Object.keys(importRegistration.input.properties), ["archive", "replace", "verify_only"])
        assert.equal(result.content, '{"status":{"manifest":"valid","checksums":"valid","attachments":"none"}}')
        const call = h.engineCalls.findLast((entry) => entry.method === "tool")
        assert.equal(call?.root, genericRoot)
        assert.deepEqual(call?.params, {
            name: "fleet_import",
            input: { archive: "/workspace/imports/backup.zip", verify_only: true },
            session: "ses_inbox",
        })
        assert.deepEqual(h.storage.sets, [])
        assert.deepEqual(h.storage.removes, [])
    } finally {
        h.runCleanup()
        await flush()
    }
})

test("Inbox layout opens the board as a popup without changing layout or drafts state", async () => {
    // Boundary kind (R-0003): collaboration test with fake GUI host ports.
    // Arrange
    const inboxSession: GuiSession = {
        directory: "/workspace/generic-app",
        id: "ses_inbox",
        server: { id: "server-1" },
    }
    const popups: GuiSession[] = []
    const sides: GuiSession[] = []
    const viewModes: string[] = []
    const tabs: Array<{ server: string; id: string }> = []
    const toasts: Array<{ description: string; variant: ToastVariant }> = []
    const ports: SetupPorts = {
        session: () => inboxSession,
        t: (key) => key,
        toast: (description, variant) => toasts.push({ description, variant }),
        dialogs: {
            alert: async () => undefined,
            prompt: async () => undefined,
        },
        bridge: {
            call: async () => ({ ok: true }),
            tick: async () => ({ started: true }),
            pause: async () => ({ ok: true }),
            resume: async () => ({ ok: true }),
            loop: async () => ({ paused: false, ticks: 0 }),
            restartLoop: async () => ({ ok: true, action: "restarted" }),
        },
        openTab: (server, id) => tabs.push({ server, id }),
        boardPresence: async () => "present",
        storedTabs: () => [],
        closeTab: () => undefined,
        viewMode: () => "side",
        setViewMode: (mode) => viewModes.push(mode),
        openPopup: (value) => popups.push(value),
        openSide: (value) => sides.push(value),
        hasShellTab: () => false,
    }
    const controller = createSetupController(ports)

    // Act
    controller.open()
    await settle()

    // Assert
    assert.deepEqual(popups, [inboxSession])
    assert.deepEqual(sides, [])
    assert.deepEqual(viewModes, [])
    assert.deepEqual(tabs, [])
    assert.deepEqual(toasts, [])
})
