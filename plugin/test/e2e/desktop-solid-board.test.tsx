import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)

// True external-boundary integration tests: a real Chromium host (selected VM
// only, behind the fail-closed UI execution guard) loads the actual Solid GUI
// board bundled by the owned host server, with deterministic tagged tasks.
// The structural checks cover the side panel, the popup, and the Inbox layout.
// Tag chip and tag filter selectors are asserted by the tag feature's own
// tests once the board renders them; this suite proves the board mounts and
// stays inside the viewport in every layout.

type Layout = { name: string; query: string }
const layouts: Layout[] = [
    { name: "side panel", query: "mode=side&width=623" },
    { name: "popup", query: "mode=popup" },
    { name: "Inbox", query: "mode=inbox" },
]

async function waitForBoardText(host: DesktopGuiHost, text: string, timeoutMs = 15000): Promise<boolean> {
    const deadline = Date.now() + timeoutMs
    while (Date.now() < deadline) {
        if (await host.evaluate<boolean>(`document.body.innerText.includes(${JSON.stringify(text)})`)) return true
        await new Promise((resolve) => setTimeout(resolve, 100))
    }
    return false
}

describe(
    "OpenCode Desktop Solid Fleet board harness",
    () => {
        let server: PluginHostServer
        let host: DesktopGuiHost

        beforeAll(async () => {
            server = await startPluginHostServer({
                solidBoard: true,
                boardPort: createBoardDataPort({ state: "tagged" }),
            })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            if (host) await host.close()
            if (server) await server.close()
        })

        it.each(layouts)("mounts the Solid board with tagged tasks in the $name layout", async ({ query }) => {
            // Arrange
            await host.navigate(`${server.url}/solid/?${query}`)

            // Act
            const mounted = await waitForBoardText(host, "Backlog alpha")

            // Assert
            expect(mounted).toBe(true)
            expect(server.rpcCalls().some((call) => call.inner === "board_tasks")).toBe(true)
        })

        it.each(layouts)("keeps the Solid board inside the viewport in the $name layout", async ({ query }) => {
            // Arrange
            await host.navigate(`${server.url}/solid/?${query}`)
            await waitForBoardText(host, "Backlog alpha")

            // Act
            const overflow = await host.evaluate<number>(
                "document.documentElement.scrollWidth - document.documentElement.clientWidth",
            )

            // Assert
            expect(overflow).toBeLessThanOrEqual(0)
        })
    },
    timeouts.testTimeoutMs,
)
