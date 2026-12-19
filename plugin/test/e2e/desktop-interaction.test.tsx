import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)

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

async function waitForText(host: DesktopGuiHost, key: string, expected: string, timeoutMs = 5000): Promise<string> {
    const deadline = Date.now() + timeoutMs
    let last = ""
    while (Date.now() < deadline) {
        last = (await host.exists(key)) ? await host.text(key) : ""
        if (last === expected) return last
        await new Promise((resolve) => setTimeout(resolve, 50))
    }
    return last
}

async function waitForMissing(host: DesktopGuiHost, key: string, timeoutMs = 5000): Promise<boolean> {
    const deadline = Date.now() + timeoutMs
    while (Date.now() < deadline) {
        if (!(await host.exists(key))) return true
        await new Promise((resolve) => setTimeout(resolve, 50))
    }
    return !(await host.exists(key))
}

type BoardScrollState = {
    scrollTop: number
    scrollLeft: number
    scrollHeight: number
    scrollWidth: number
    clientHeight: number
    clientWidth: number
    overflowY: string
    overflowX: string
    lastCardTop: number
}

async function boardScrollState(host: DesktopGuiHost): Promise<BoardScrollState> {
    return host.evaluate<BoardScrollState>(`(() => {
        const row = document.querySelector('[data-key="fleet-columns"]');
        const card = document.querySelector('[data-key="fleet-card-T-0101"]');
        const style = getComputedStyle(row);
        return {
            scrollTop: row.scrollTop,
            scrollLeft: row.scrollLeft,
            scrollHeight: row.scrollHeight,
            scrollWidth: row.scrollWidth,
            clientHeight: row.clientHeight,
            clientWidth: row.clientWidth,
            overflowY: style.overflowY,
            overflowX: style.overflowX,
            lastCardTop: card ? card.getBoundingClientRect().top : 0
        };
    })()`)
}

async function waitForScroll(
    host: DesktopGuiHost,
    probe: (state: BoardScrollState) => boolean,
    timeoutMs = 5000,
): Promise<BoardScrollState> {
    const deadline = Date.now() + timeoutMs
    let last = await boardScrollState(host)
    while (!probe(last) && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 50))
        last = await boardScrollState(host)
    }
    return last
}

describe(
    "OpenCode Desktop Fleet GUI interaction harness",
    () => {
        let server: PluginHostServer
        let host: DesktopGuiHost

        beforeAll(async () => {
            server = await startPluginHostServer()
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
        }, timeouts.hookTimeoutMs)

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
            expect(await host.attribute("host-panel", "data-width")).toBe("623")
            expect(await host.attribute("host-panel", "data-delays")).toBe("5")
            const backlogBox = await host.rect("fleet-column-backlog")
            const readyBox = await host.rect("fleet-column-ready")
            expect(Math.round(backlogBox.width)).toBe(230)
            expect(Math.round(readyBox.width)).toBe(230)
            expect(Math.abs(backlogBox.y - readyBox.y)).toBeLessThan(2)
            expect(readyBox.x).toBeGreaterThan(backlogBox.x)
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
                beforeDirection === "Desc ↓" ? "Asc ↑" : "Desc ↓",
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
            expect(await host.text("host-select-title")).toBe("Sort Backlog")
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
            expect(await host.text("fleet-sort-backlog")).toBe("Priority")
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
            expect(await host.attribute("host-dialog-board", "data-delays")).toBe("5")
            expect(await host.cardOrder("backlog")).toEqual(["T-0102", "T-0103", "T-0101"])
            expect(await host.attribute("fleet-column-backlog", "data-w")).toBe("230")
            expect(await host.attribute("fleet-panel", "data-pad")).toBe("8")
            const backlogBox = await host.rect("fleet-column-backlog")
            const readyBox = await host.rect("fleet-column-ready")
            expect(Math.abs(backlogBox.y - readyBox.y)).toBeLessThan(2)
            expect(readyBox.x).toBeGreaterThan(backlogBox.x)
        })

        it("keeps fixed-width horizontal columns in the side panel at a narrow supported width", async () => {
            // Arrange
            await host.navigate(`${server.url}/?width=360`)
            await host.waitForKey("host-command-open")

            // Act
            await host.clickKey("host-command-open")

            // Assert
            await host.waitForKey("fleet-card-T-0101")
            expect(await host.attribute("host-panel", "data-width")).toBe("360")
            expect(await host.attribute("fleet-column-backlog", "data-w")).toBe("230")
            expect(await host.attribute("fleet-panel", "data-pad")).toBe("8")
            const backlogBox = await host.rect("fleet-column-backlog")
            const readyBox = await host.rect("fleet-column-ready")
            expect(Math.abs(backlogBox.y - readyBox.y)).toBeLessThan(2)
            expect(readyBox.x).toBeGreaterThan(backlogBox.x)
            expect(backlogBox.width).toBeLessThanOrEqual(360)
        })

        it("scrolls the board vertically with a real mouse wheel at a bounded panel height", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?height=320`)
            const before = await boardScrollState(host)

            // Act
            await host.wheelKey("fleet-columns", 0, 240)

            // Assert
            expect(before.overflowY).toBe("auto")
            expect(before.scrollHeight).toBeGreaterThan(before.clientHeight)
            expect(before.scrollTop).toBe(0)
            const after = await waitForScroll(host, (state) => state.scrollTop > 0)
            expect(after.scrollTop).toBeGreaterThan(0)
            expect(after.scrollTop).toBeLessThanOrEqual(after.scrollHeight - after.clientHeight + 1)
            expect(after.lastCardTop).toBeLessThan(before.lastCardTop)
        })

        it("keeps horizontal board scrolling with a real mouse wheel at a bounded panel height", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?height=320`)
            const before = await boardScrollState(host)

            // Act
            await host.wheelKey("fleet-columns", 240, 0)

            // Assert
            expect(before.overflowX).toBe("auto")
            expect(before.scrollWidth).toBeGreaterThan(before.clientWidth)
            expect(before.scrollLeft).toBe(0)
            const after = await waitForScroll(host, (state) => state.scrollLeft > 0)
            expect(after.scrollLeft).toBeGreaterThan(0)
            expect(after.scrollLeft).toBeLessThanOrEqual(after.scrollWidth - after.clientWidth + 1)
        })

        it("filters cards and shows the active query and match count", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?prompt=alpha`)

            // Act
            await host.clickKey("fleet-search")

            // Assert
            await host.waitForKey("fleet-filter-status")
            expect(await host.text("fleet-filter-query")).toBe("Filter: alpha")
            expect(await host.text("fleet-filter-count")).toBe("2 matches")
            expect(await host.cardOrder("backlog")).toEqual(["T-0101"])
            expect(await host.cardOrder("ready")).toEqual(["T-0201"])
        })

        it("clears the active filter and restores every card", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?prompt=alpha`)
            await host.clickKey("fleet-search")
            await host.waitForKey("fleet-filter-status")

            // Act
            await host.clickKey("fleet-clear-filter")

            // Assert
            expect(await waitForMissing(host, "fleet-filter-status")).toBe(true)
            expect(await host.cardOrder("backlog")).toEqual(["T-0102", "T-0103", "T-0101"])
        })

        it("labels filtered-empty columns with no matches", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?prompt=missing`)

            // Act
            await host.clickKey("fleet-search")

            // Assert
            await host.waitForKey("fleet-filter-status")
            expect(await host.text("fleet-filter-count")).toBe("0 matches")
            expect(await host.text("fleet-empty-backlog")).toBe("No matches")
        })

        it("opens task detail as a dialog overlay while keeping the board mounted", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)

            // Act
            await host.clickKey("fleet-card-T-0101")

            // Assert
            await host.waitForKey("host-dialog-task")
            await host.waitForKey("fleet-detail")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")
            expect(await host.text("fleet-detail-title")).toBe("Backlog alpha")
            expect(await host.exists("host-panel")).toBe(true)
            expect(await host.exists("fleet-columns")).toBe(true)
            expect(await host.exists("fleet-rules-panel")).toBe(false)
        })

        it("closes task detail and removes the overlay dialog", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("fleet-detail")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")

            // Act
            await host.clickKey("fleet-detail-close")

            // Assert
            expect(await waitForMissing(host, "host-dialog-task")).toBe(true)
            expect(await waitForMissing(host, "fleet-detail")).toBe(true)
            await host.waitForKey("fleet-columns")
        })

        it("closes task detail in the popup and restores the board popup", async () => {
            // Arrange
            await host.navigate(`${server.url}/?mode=popup`)
            await host.waitForKey("host-command-open")
            await host.clickKey("host-command-open")
            await host.waitForKey("host-dialog-board")
            await host.waitForKey("fleet-card-T-0101")
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("host-dialog-task")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")

            // Act
            await host.clickKey("fleet-detail-close")

            // Assert
            await host.waitForKey("host-dialog-board")
            expect(await waitForMissing(host, "host-dialog-task")).toBe(true)
            await host.waitForKey("fleet-columns")
            expect(await host.exists("fleet-card-T-0101")).toBe(true)
        })

        it("closes task detail when the host dismisses the dialog overlay", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("host-dialog-task")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")

            // Act
            await host.evaluate<string | null>("globalThis.__fleetHost.dismissDialog()")

            // Assert
            expect(await waitForMissing(host, "host-dialog-task")).toBe(true)
            expect(await waitForMissing(host, "fleet-detail")).toBe(true)
            await host.waitForKey("fleet-columns")
        })

        it("restores the board popup when the host dismisses the task detail dialog", async () => {
            // Arrange
            await host.navigate(`${server.url}/?mode=popup`)
            await host.waitForKey("host-command-open")
            await host.clickKey("host-command-open")
            await host.waitForKey("host-dialog-board")
            await host.waitForKey("fleet-card-T-0101")
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("host-dialog-task")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")

            // Act
            await host.evaluate<string | null>("globalThis.__fleetHost.dismissDialog()")

            // Assert
            await host.waitForKey("host-dialog-board")
            expect(await waitForMissing(host, "host-dialog-task")).toBe(true)
            await host.waitForKey("fleet-columns")
            expect(await host.exists("fleet-card-T-0101")).toBe(true)
        })

        it("opens rules from Fleet actions after closing task detail", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("fleet-detail")
            await waitForText(host, "fleet-detail-title", "Backlog alpha")
            await host.clickKey("fleet-detail-close")
            expect(await waitForMissing(host, "host-dialog-task")).toBe(true)
            await host.clickKey("fleet-fleet-actions")
            await host.waitForKey("host-select-option-4")

            // Act
            await host.clickKey("host-select-option-4")

            // Assert
            await host.waitForKey("fleet-rules-panel")
            expect(await host.exists("fleet-detail")).toBe(false)
            expect(await host.exists("fleet-columns")).toBe(false)
            expect(await host.exists("fleet-rules-close")).toBe(true)
        })

        it("closes the rules panel and restores the board columns", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-fleet-actions")
            await host.waitForKey("host-select-option-4")
            await host.clickKey("host-select-option-4")
            await host.waitForKey("fleet-rules-panel")

            // Act
            await host.clickKey("fleet-rules-close")

            // Assert
            expect(await waitForMissing(host, "fleet-rules-panel")).toBe(true)
            await host.waitForKey("fleet-columns")
        })

        it("switches from the side panel to the popup from the toolbar", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)

            // Act
            await host.clickKey("fleet-switch-view")

            // Assert
            await host.waitForKey("host-dialog-board")
            expect(await host.exists("host-panel")).toBe(false)
            expect(await host.text("host-toast")).toBe("Fleet board opens as a popup.")
            expect(await host.attribute("fleet-column-backlog", "data-w")).toBe("230")
        })

        it("returns from the popup to the side panel from the toolbar", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-switch-view")
            await host.waitForKey("host-dialog-board")

            // Act
            await host.clickKey("fleet-switch-view")

            // Assert
            await host.waitForKey("host-panel")
            expect(await waitForMissing(host, "host-dialog-board")).toBe(true)
            expect(await host.text("host-toast")).toBe("Fleet board opens in the side panel.")
            await host.waitForKey("fleet-columns")
        })

        it("keeps the forced popup open when the disabled view switch is clicked", async () => {
            // Arrange
            await host.navigate(`${server.url}/?mode=popup`)
            await host.waitForKey("host-command-open")
            await host.clickKey("host-command-open")
            await host.waitForKey("host-dialog-board")
            await host.waitForKey("fleet-switch-view")

            // Act
            await host.clickKey("fleet-switch-view")
            await new Promise((resolve) => setTimeout(resolve, 100))

            // Assert
            expect(await host.text("fleet-switch-view")).toBe("Popup only")
            expect(await host.attribute("fleet-switch-view", "data-disabled")).toBe("true")
            expect(await host.exists("host-dialog-board")).toBe(true)
            expect(await host.exists("host-toast")).toBe(false)
        })

        it("toggles sort linking from the toolbar", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)

            // Act
            await host.clickKey("fleet-sort-link")

            // Assert
            expect(await waitForText(host, "fleet-sort-link", "Link sorts: off")).toBe("Link sorts: off")
        })

        it("shows an actionable deadline instead of an opaque host timeout", async () => {
            // Arrange
            await host.navigate(`${server.url}/?state=timeout`)

            // Act
            await host.clickKey("host-command-open")

            // Assert
            await host.waitForKey("fleet-error-text")
            const message = await host.text("fleet-error-text")
            expect(message).toContain('Fleet request "ensure" did not finish within 30 seconds')
            expect(message).toContain("Choose Retry")
            expect(message).not.toContain("/api/rpc/")
            expect(await host.exists("fleet-retry")).toBe(true)
        })

        it("shows the missing-board next step and Check again control", async () => {
            // Arrange
            await host.navigate(`${server.url}/?state=missing`)
            await host.waitForKey("host-command-open")

            // Act
            await host.clickKey("host-command-open")

            // Assert
            await host.waitForKey("fleet-missing-title")
            expect(await host.text("fleet-missing-detail")).toContain("fleet_init")
            expect(await host.exists("fleet-missing-check")).toBe(true)
        })

        it("reloads the board through Check again after the project is initialized", async () => {
            // Arrange
            await host.navigate(`${server.url}/?state=missing`)
            await host.waitForKey("host-command-open")
            await host.clickKey("host-command-open")
            await host.waitForKey("fleet-missing-check")
            await host.evaluate("globalThis.__fleetMissingReady = true")

            // Act
            await host.clickKey("fleet-missing-check")

            // Assert
            await host.waitForKey("fleet-columns")
            expect(await waitForMissing(host, "fleet-missing")).toBe(true)
        })

        it("sends the routed project directory to every board RPC", async () => {
            // Arrange
            server.clearRpcCalls()
            const directory = "/workspace/other-project"

            // Act
            await openPanel(host, `${server.url}/?directory=${encodeURIComponent(directory)}`)

            // Assert
            const calls = server.rpcCalls()
            expect(calls.length).toBeGreaterThan(0)
            expect(calls.every((call) => call.directory === directory)).toBe(true)
            expect(calls.some((call) => call.inner === "ensure")).toBe(true)
            expect(calls.some((call) => call.inner === "board_tasks")).toBe(true)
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
    },
    timeouts.testTimeoutMs,
)
