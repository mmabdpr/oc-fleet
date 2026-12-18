import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

// True external-boundary integration tests (R-0003): a real Chromium browser
// host opens the actual packaged Fleet Psychoscript GUI modules through the
// owned browser host adapter and receives real CDP mouse press/release events.
// Deterministic board data comes from the owned board data port over loopback.
// The fixture uses an isolated temporary browser profile and never touches the
// user's OpenCode layout or drafts.sqlite (R-0016). The browser-side host
// adapter emulates the Desktop Psychoscript host services and loads the actual
// packaged plugin/gui modules; the pinned host contract fixtures live under
// plugin/test/contracts/psychoscript.ts and plugin/test/support/psychoscript.ts.

async function waitFor<T>(probe: () => Promise<T>, expected: T, timeoutMs = 5000): Promise<T> {
    const deadline = Date.now() + timeoutMs
    let last = await probe()
    while (last !== expected && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 50))
        last = await probe()
    }
    return last
}

async function waitForCards(host: DesktopGuiHost, columnId: string, expected: string[]): Promise<string[]> {
    const deadline = Date.now() + 5000
    let last = await host.cardOrder(columnId)
    while (JSON.stringify(last) !== JSON.stringify(expected) && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 50))
        last = await host.cardOrder(columnId)
    }
    return last
}

async function openPanel(host: DesktopGuiHost, url: string): Promise<void> {
    await host.navigate(url)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

describe("OpenCode Desktop Fleet GUI interaction harness", () => {
    let server: PluginHostServer
    let host: DesktopGuiHost

    beforeAll(async () => {
        server = await startPluginHostServer()
        host = await launchChromeGuiHost()
    })

    afterAll(async () => {
        if (host) await host.close()
        if (server) await server.close()
    })

    it("opens the Fleet board panel through the real command palette mouse path", async () => {
        // Arrange
        await host.navigate(`${server.url}/`)

        // Act
        await host.clickKey("host-command-open")

        // Assert
        await host.waitForKey("fleet-title")
        await host.waitForKey("fleet-card-T-0101")
        expect(await host.text("fleet-title")).toBe("Fleet board")
        expect(await host.exists("host-panel")).toBe(true)
        expect(await host.exists("fleet-column-backlog")).toBe(true)
        expect(await host.exists("fleet-column-ready")).toBe(true)
        expect(await host.cardOrder("backlog")).toEqual(["T-0102", "T-0103", "T-0101"])
    })

    it("does not change backlog sort on mouse press before release", async () => {
        // Arrange
        await openPanel(host, `${server.url}/`)
        const beforeDirection = await host.text("fleet-sort-flip-backlog")
        const beforeOrder = await host.cardOrder("backlog")

        // Act
        await host.pressKey("fleet-sort-flip-backlog")
        let directionAfterPress: string | undefined
        let orderAfterPress: string[] | undefined
        try {
            directionAfterPress = await host.text("fleet-sort-flip-backlog")
            orderAfterPress = await host.cardOrder("backlog")
        } finally {
            await host.releaseKey("fleet-sort-flip-backlog")
        }

        // Assert
        expect(directionAfterPress).toBe(beforeDirection)
        expect(orderAfterPress).toEqual(beforeOrder)
    })

    it("flips backlog sort direction when the mouse release completes the click", async () => {
        // Arrange
        await openPanel(host, `${server.url}/`)
        const beforeDirection = await host.text("fleet-sort-flip-backlog")

        // Act
        await host.clickKey("fleet-sort-flip-backlog")

        // Assert
        const directionChanged = await waitFor(
            () => host.text("fleet-sort-flip-backlog"),
            beforeDirection === "↓" ? "↑" : "↓",
        )
        expect(directionChanged).not.toBe(beforeDirection)
        expect(await waitForCards(host, "backlog", ["T-0101", "T-0103", "T-0102"])).toEqual([
            "T-0101",
            "T-0103",
            "T-0102",
        ])
    })

    it("opens the sort choices dialog from a mouse press and release", async () => {
        // Arrange
        await openPanel(host, `${server.url}/`)

        // Act
        await host.clickKey("fleet-sort-backlog")

        // Assert
        await host.waitForKey("host-select-dialog")
        expect(await host.text("host-select-title")).toBe("Sort backlog")
        expect(await host.text("host-select-option-1")).toBe("Priority")
    })

    it("applies the priority sort chosen with a mouse click in the sort dialog", async () => {
        // Arrange
        await openPanel(host, `${server.url}/`)
        await host.clickKey("fleet-sort-backlog")
        await host.waitForKey("host-select-option-1")

        // Act
        await host.clickKey("host-select-option-1")

        // Assert
        expect(await waitForCards(host, "backlog", ["T-0101", "T-0103", "T-0102"])).toEqual([
            "T-0101",
            "T-0103",
            "T-0102",
        ])
        expect(await host.text("fleet-sort-backlog")).toBe("P")
        expect(await host.exists("host-select-dialog")).toBe(false)
    })

    it("opens the Fleet board popup in a narrow layout without a session tab", async () => {
        // Arrange
        await host.navigate(`${server.url}/?mode=popup`)
        await host.waitForKey("host-command-open")

        // Act
        await host.clickKey("host-command-open")

        // Assert
        await host.waitForKey("host-dialog-board")
        await host.waitForKey("fleet-card-T-0101")
        expect(await host.text("fleet-title")).toBe("Fleet board")
        expect(await host.exists("host-panel")).toBe(false)
        expect(await host.cardOrder("backlog")).toEqual(["T-0102", "T-0103", "T-0101"])
    })

    it("rejects navigation when the browser GUI host reports an error", async () => {
        // Arrange
        const url = `${server.url}/?mode=error`

        // Act
        const navigation = host.navigate(url)

        // Assert
        await expect(navigation).rejects.toThrow("browser GUI host failed: test host error")
    })

    it("times out when a waited-for browser element never appears", async () => {
        // Arrange
        await host.navigate(`${server.url}/`)

        // Act
        const wait = host.waitForKey("missing-key", 100)

        // Assert
        await expect(wait).rejects.toThrow("browser condition timed out")
    })

    it("surfaces browser evaluation failures for an invalid selector key", async () => {
        // Arrange
        await host.navigate(`${server.url}/`)

        // Act
        const wait = host.waitForKey("\n", 100)

        // Assert
        await expect(wait).rejects.toThrow("browser evaluation failed")
    })

    it("reports a missing browser element when pressing an absent key", async () => {
        // Arrange
        await host.navigate(`${server.url}/`)

        // Act
        const press = host.pressKey("missing-key")

        // Assert
        await expect(press).rejects.toThrow("browser element not found: missing-key")
    })

    it("reports a missing browser element when reading absent text", async () => {
        // Arrange
        await host.navigate(`${server.url}/`)

        // Act
        const text = host.text("missing-key")

        // Assert
        await expect(text).rejects.toThrow("browser element not found: missing-key")
    })

    it("toggles the Fleet panel directly when no session is routed", async () => {
        // Arrange
        await host.navigate(`${server.url}/?mode=no-session`)
        await host.waitForKey("host-command-open")

        // Act
        await host.clickKey("host-command-open")

        // Assert
        await host.waitForKey("fleet-title")
        expect(await host.exists("host-panel")).toBe(true)
        expect(await host.text("fleet-title")).toBe("Fleet board")
    })
})
