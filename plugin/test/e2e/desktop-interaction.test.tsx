import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { mkdirSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { closeAll, desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { createBoardDataPort, type BoardDataPort } from "./harness/board-data.ts"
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

const TAGGED_FIXTURE_TAGS: Record<string, string[]> = {
    "T-0101": [
        "alpha",
        "coordination",
        "desktop",
        "display",
        "filtering",
        "gui",
        "keyboard",
        "layout",
        "mobile",
        "narrow",
        "overflow",
        "popup",
        "responsive",
        "sidebar",
        "tags",
        "toolbar",
        "very-long-tag-name",
    ],
    "T-0102": ["beta"],
    "T-0103": ["alpha"],
    "T-0201": ["alpha"],
    "T-0202": ["beta"],
    "T-0203": ["gamma"],
}

function createTaggedBoardPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if ((method !== "board_tasks" && method !== "list") || !Array.isArray(result)) return result
            return result.map((entry) => {
                if (!entry || typeof entry !== "object") return entry
                const id = (entry as { id?: unknown }).id
                if (typeof id !== "string") return entry
                return {
                    ...entry,
                    tags: TAGGED_FIXTURE_TAGS[id] ?? [],
                    ...(id === "T-0102" ? { risk: "risky" } : {}),
                }
            })
        },
    }
}

function artifactsRoot(): string {
    return (
        process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e")
    )
}

async function saveDesktopScreenshot(host: DesktopGuiHost, scenario: string): Promise<void> {
    const dir = join(artifactsRoot(), "desktop-interaction", scenario)
    mkdirSync(dir, { recursive: true })
    const image = await host.screenshot()
    writeFileSync(join(dir, "after.png"), Buffer.from(image, "base64"))
}

async function applyTagFilter(
    host: DesktopGuiHost,
    _controlKey: string,
    title: string,
    value: string,
): Promise<{ title: string; closed: boolean }> {
    await host.clickKey("fleet-filter")
    await host.waitForKey("host-select-dialog")
    await host.clickKey("host-select-option-0")
    await host.waitForKey("host-prompt-dialog")
    const shown = await waitForText(host, "host-prompt-title", title)
    await host.clickKey("host-prompt-input")
    await host.typeText(value)
    await host.clickKey("host-prompt-confirm")
    return { title: shown, closed: await waitForMissing(host, "host-prompt-dialog") }
}

async function applyColumnTagFilter(
    host: DesktopGuiHost,
    controlKey: string,
    title: string,
    value: string,
): Promise<{ title: string; closed: boolean }> {
    await host.clickKey(controlKey)
    await host.waitForKey("host-prompt-dialog")
    const shown = await waitForText(host, "host-prompt-title", title)
    await host.clickKey("host-prompt-input")
    await host.typeText(value)
    await host.clickKey("host-prompt-confirm")
    return { title: shown, closed: await waitForMissing(host, "host-prompt-dialog") }
}

const tagLayouts = [
    { name: "sidebar", query: "?width=360", container: "host-panel" },
    { name: "popup", query: "?mode=popup&width=360", container: "host-dialog-board" },
] as const

describe(
    "OpenCode Desktop Fleet GUI interaction harness",
    () => {
        let server: PluginHostServer
        let taggedServer: PluginHostServer
        let host: DesktopGuiHost

        beforeAll(async () => {
            server = await startPluginHostServer()
            taggedServer = await startPluginHostServer({ boardPort: createTaggedBoardPort() })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            await closeAll([host, taggedServer, server])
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
            expect(await host.exists("fleet-list")).toBe(true)
            expect(await host.exists("fleet-lanes")).toBe(true)
            expect(await host.cardOrder("backlog")).toEqual(["T-0102", "T-0103", "T-0101"])
            expect(await host.cardOrder("ready")).toEqual(["T-0202", "T-0203", "T-0201"])
            expect(await host.attribute("host-panel", "data-width")).toBe("623")
            expect(await host.attribute("host-panel", "data-delays")).toBe("5")
            const panelBox = await host.rect("host-panel")
            const cardBox = await host.rect("fleet-card-T-0101")
            expect(cardBox.x).toBeGreaterThanOrEqual(panelBox.x)
            expect(cardBox.x + cardBox.width).toBeLessThanOrEqual(panelBox.x + panelBox.width + 1)
        })

        it("does not open the sort menu on mouse press before release", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)

            // Act
            await host.pressKey("fleet-sort")
            let dialogAfterPress: boolean | undefined
            try {
                dialogAfterPress = await host.exists("host-select-dialog")
            } finally {
                await host.releaseKey("fleet-sort")
            }

            // Assert
            expect(dialogAfterPress).toBe(false)
            if (await host.exists("host-select-dialog")) await host.clickKey("host-select-option-0")
        })

        it("opens the sort menu when the mouse release completes the click", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.pressKey("fleet-sort")

            // Act
            await host.releaseKey("fleet-sort")

            // Assert
            await host.waitForKey("host-select-dialog")
            expect(await host.text("host-select-title")).toBe("Sort · Last changed")
            expect(await host.text("host-select-option-1")).toBe("Priority")
        })

        it("applies the priority sort chosen with a mouse click in the sort menu", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-sort")
            await host.waitForKey("host-select-option-1")

            // Act
            await host.clickKey("host-select-option-1")

            // Assert
            expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                "T-0102",
                "T-0103",
                "T-0101",
            ])
            expect(await host.text("fleet-sort")).toBe("Priority")
            expect(await host.exists("host-select-dialog")).toBe(false)
        })

        it("applies the topological sort chosen with a mouse click and orders prerequisites first", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-sort")
            await host.waitForKey("host-select-option-8")
            expect(await host.text("host-select-option-8")).toBe("Topological sort")

            // Act
            await host.clickKey("host-select-option-8")

            // Assert
            expect(await waitForCards(host, "backlog", ["T-0102", "T-0101", "T-0103"])).toEqual([
                "T-0102",
                "T-0101",
                "T-0103",
            ])
            expect(await host.text("fleet-sort")).toBe("Topological sort")
            expect(await host.exists("fleet-sort-flip-backlog")).toBe(false)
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
            const expectedDirection = beforeDirection === "Desc ↓" ? "Asc ↑" : "Desc ↓"
            expect(await waitForText(host, "fleet-sort-flip-backlog", expectedDirection)).toBe(expectedDirection)
            expect(await waitForCards(host, "backlog", ["T-0101", "T-0103", "T-0102"])).toEqual([
                "T-0101",
                "T-0103",
                "T-0102",
            ])
        })

        it("opens the column sort choices dialog from a mouse press and release", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)

            // Act
            await host.clickKey("fleet-sort-backlog")

            // Assert
            await host.waitForKey("host-select-dialog")
            expect(await host.text("host-select-title")).toBe("Sort Backlog")
            expect(await host.text("host-select-option-1")).toBe("Priority")
        })

        it("applies the priority sort chosen per column with a mouse click in the sort dialog", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-sort-backlog")
            await host.waitForKey("host-select-option-1")

            // Act
            await host.clickKey("host-select-option-1")

            // Assert
            expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                "T-0102",
                "T-0103",
                "T-0101",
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
            expect(await host.attribute("fleet-panel", "data-pad")).toBe("12")
            expect(await host.exists("fleet-list")).toBe(true)
            expect(await host.exists("fleet-lanes")).toBe(true)
        })

        it("keeps whole horizontal columns in the side panel at a narrow supported width", async () => {
            // Arrange
            await host.navigate(`${server.url}/?width=360`)
            await host.waitForKey("host-command-open")

            // Act
            await host.clickKey("host-command-open")

            // Assert
            await host.waitForKey("fleet-card-T-0101")
            expect(await host.attribute("host-panel", "data-width")).toBe("360")
            expect(await host.attribute("fleet-panel", "data-pad")).toBe("12")
            const cardBox = await host.rect("fleet-card-T-0101")
            expect(cardBox.width).toBeLessThanOrEqual(360)
            expect(await host.exists("fleet-lanes")).toBe(true)
        })

        it("filters cards and shows the active query and match count", async () => {
            // Arrange
            await openPanel(host, `${server.url}/?prompt=alpha`)

            // Act
            await host.clickKey("fleet-search")

            // Assert
            await host.waitForKey("fleet-filter-status")
            expect(await host.text("fleet-filter-query")).toBe("Search: alpha")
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
            await host.waitForKey("fleet-no-match-title")
            expect(await host.text("fleet-no-match-title")).toBe("No matches")
            expect(await host.text("fleet-clear-filter")).toBe("Clear filters")
            expect(await host.exists("fleet-filter-status")).toBe(false)
            expect(await host.exists("fleet-card-T-0101")).toBe(false)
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
            expect(await host.exists("fleet-list")).toBe(true)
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
            await host.waitForKey("fleet-list")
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
            await host.waitForKey("fleet-list")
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
            await host.waitForKey("fleet-list")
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
            await host.waitForKey("fleet-list")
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
            expect(await host.exists("fleet-list")).toBe(false)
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
            await host.waitForKey("fleet-list")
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
            expect(await host.exists("fleet-list")).toBe(true)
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
            await host.waitForKey("fleet-list")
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

        it("toggles sort linking from the sort menu", async () => {
            // Arrange
            await openPanel(host, `${server.url}/`)
            await host.clickKey("fleet-sort")
            await host.waitForKey("host-select-option-10")
            expect(await host.text("host-select-option-10")).toBe("Link sorts: on")

            // Act
            await host.clickKey("host-select-option-10")

            // Assert
            expect(await waitForMissing(host, "host-select-dialog")).toBe(true)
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
            await host.waitForKey("fleet-list")
            expect(await waitForMissing(host, "fleet-missing")).toBe(true)
        })

        it("sends the routed project directory to every board RPC", async () => {
            // Arrange
            await host.navigate(`${server.url}/`)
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

        for (const layout of tagLayouts) {
            it(`filters the ${layout.name} board by one tag at narrow width`, async () => {
                // Arrange
                await openPanel(host, `${taggedServer.url}/${layout.query}`)

                // Act
                const prompt = await applyTagFilter(host, "fleet-tag-filter", "Filter by tags", "alpha")

                // Assert
                expect(prompt).toEqual({ title: "Filter by tags", closed: true })
                expect(await waitForCards(host, "backlog", ["T-0103", "T-0101"])).toEqual(["T-0103", "T-0101"])
                expect(await host.exists(layout.container)).toBe(true)
                expect(await waitForCards(host, "ready", ["T-0201"])).toEqual(["T-0201"])
                expect(await waitForMissing(host, "fleet-card-T-0102")).toBe(true)
                expect(await waitForMissing(host, "fleet-card-T-0202")).toBe(true)
                expect(await waitForMissing(host, "fleet-card-T-0203")).toBe(true)
                await saveDesktopScreenshot(host, `${layout.name}-board-tag-filter`)
                expect(await host.text("fleet-card-tags-T-0101")).toMatch(/^#alpha .* \+[0-9]+$/)
                expect(await host.text("fleet-card-tags-T-0103")).toBe("#alpha")
                expect(await host.text("fleet-card-tags-T-0201")).toBe("#alpha")
                for (const id of ["T-0101", "T-0103", "T-0201"]) {
                    const cardBox = await host.rect(`fleet-card-${id}`)
                    const tagsBox = await host.rect(`fleet-card-tags-${id}`)
                    expect(tagsBox.x).toBeGreaterThanOrEqual(cardBox.x - 0.5)
                    expect(tagsBox.y).toBeGreaterThanOrEqual(cardBox.y - 0.5)
                    expect(tagsBox.x + tagsBox.width).toBeLessThanOrEqual(cardBox.x + cardBox.width + 0.5)
                    expect(tagsBox.y + tagsBox.height).toBeLessThanOrEqual(cardBox.y + cardBox.height + 0.5)
                }
            })

            it(`filters only the backlog column by tag in the ${layout.name} board at narrow width`, async () => {
                // Arrange
                await openPanel(host, `${taggedServer.url}/${layout.query}`)

                // Act
                const prompt = await applyColumnTagFilter(host, "fleet-tag-backlog", "Filter Backlog by tags", "alpha")

                // Assert
                expect(prompt).toEqual({ title: "Filter Backlog by tags", closed: true })
                expect(await waitForCards(host, "backlog", ["T-0103", "T-0101"])).toEqual(["T-0103", "T-0101"])
                expect(await host.exists("fleet-card-T-0102")).toBe(false)
                expect(await host.exists("fleet-card-T-0202")).toBe(true)
                expect(await host.exists("fleet-card-T-0203")).toBe(true)
                expect(await host.text("fleet-tag-backlog")).toBe("#1")
                await saveDesktopScreenshot(host, `${layout.name}-column-tag-filter`)
            })

            it(`filters the ${layout.name} board by Risky only at narrow width`, async () => {
                // Arrange
                await openPanel(host, `${taggedServer.url}/${layout.query}`)

                // Act
                await host.clickKey("fleet-filter")
                await host.waitForKey("host-select-dialog")
                await host.clickKey("host-select-option-1")

                // Assert
                expect(await waitForMissing(host, "host-select-dialog")).toBe(true)
                expect(await host.exists(layout.container)).toBe(true)
                await waitForCards(host, "backlog", ["T-0102"])
                expect(await host.exists("fleet-card-T-0102")).toBe(true)
                expect(await host.exists("fleet-card-T-0101")).toBe(false)
                expect(await host.exists("fleet-card-T-0201")).toBe(false)
                expect(await host.text("fleet-filter")).toBe("Filter 1")
                await saveDesktopScreenshot(host, `${layout.name}-risky-filter`)
            })
        }
    },
    timeouts.testTimeoutMs,
)
