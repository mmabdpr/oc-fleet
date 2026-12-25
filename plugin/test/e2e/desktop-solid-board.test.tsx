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
// tests once the board renders them; this suite proves the board mounts, keeps
// its columns in one horizontally scrollable row, stays inside the viewport,
// and opens task detail as an overlay in every layout.

type Layout = { name: string; query: string }
const layouts: Layout[] = [
    { name: "sidebar", query: "mode=sidebar&width=623" },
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

// Finds the horizontal scroller that holds the board columns and reports
// whether its direct column children share one row.
const columnsProbe = (text: string) => `(() => {
  const leaf = [...document.querySelectorAll("*")].find((el) => el.children.length === 0 && el.textContent === ${JSON.stringify(text)})
  let node = leaf
  while (node && !["auto", "scroll"].includes(getComputedStyle(node).overflowX)) node = node.parentElement
  if (!node) return null
  const columns = [...node.children]
  const tops = columns.map((column) => Math.round(column.getBoundingClientRect().top))
  return { columns: columns.length, sameRow: tops.every((top) => top === tops[0]), scrolls: node.scrollWidth >= node.clientWidth }
})()`

// Opens the card with the given title and reports the overlay that holds its
// detail: its CSS position and how much of the viewport it covers.
const openDetailProbe = (text: string) => `(() => {
  const leaf = [...document.querySelectorAll("*")].find((el) => el.children.length === 0 && el.textContent === ${JSON.stringify(text)})
  leaf.click()
  return new Promise((resolve) => setTimeout(() => {
    const matches = [...document.querySelectorAll("*")].filter((el) => ["fixed", "absolute"].includes(getComputedStyle(el).position) && el.textContent.includes(${JSON.stringify(text)}))
    const overlay = matches.sort((a, b) => b.getBoundingClientRect().width * b.getBoundingClientRect().height - a.getBoundingClientRect().width * a.getBoundingClientRect().height)[0]
    if (!overlay) return resolve(null)
    const rect = overlay.getBoundingClientRect()
    resolve({ position: getComputedStyle(overlay).position, coversViewport: rect.width >= innerWidth * 0.9 && rect.height >= innerHeight * 0.9 })
  }, 1000))
})()`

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

        it.each(layouts)("keeps the board columns in one scrollable row in the $name layout", async ({ query }) => {
            // Arrange
            await host.navigate(`${server.url}/solid/?${query}`)
            await waitForBoardText(host, "Backlog alpha")

            // Act
            const probe = await host.evaluate<{ columns: number; sameRow: boolean; scrolls: boolean } | null>(
                columnsProbe("Backlog alpha"),
            )

            // Assert
            expect(probe).not.toBeNull()
            expect(probe!.columns).toBeGreaterThan(1)
            expect(probe!.sameRow).toBe(true)
            expect(probe!.scrolls).toBe(true)
        })

        it.each(layouts)("opens task detail as an overlay in the $name layout", async ({ name, query }) => {
            // Arrange
            await host.navigate(`${server.url}/solid/?${query}`)
            await waitForBoardText(host, "Backlog alpha")

            // Act
            const overlay = await host.evaluate<{ position: string; coversViewport: boolean } | null>(
                openDetailProbe("Backlog alpha"),
            )

            // Assert
            expect(overlay).not.toBeNull()
            expect(overlay!.coversViewport || name === "popup").toBe(true)
            expect(overlay!.position).toBe(name === "popup" ? "fixed" : "absolute")
        })
    },
    timeouts.testTimeoutMs,
)
