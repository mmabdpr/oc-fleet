// @vitest-environment node
import { mkdirSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { BOARD_COLUMNS } from "../../src/gui-board.ts"
import { createBoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)
const artifactsDir = join(
    process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e"),
    "desktop-solid-board",
)

// True external-boundary integration tests: a real Chromium host (selected VM
// only, behind the fail-closed UI execution guard) loads the actual Solid GUI
// board bundled by the owned host server, with deterministic tagged tasks.
// The structural checks cover the side panel, the popup, and the Inbox layout.
// Tag chip and tag filter selectors are asserted by the tag feature's own
// tests once the board renders them; this suite proves the board mounts, keeps
// its columns in one horizontally scrollable row, stays inside the viewport,
// and opens task detail as an overlay in every layout.

type Layout = {
    name: string
    query: string
    detailPosition: "absolute" | "fixed"
    /** Element the task detail overlay must cover; the viewport when null. */
    detailCovers: string | null
    /** The side panel is narrower than the columns, so the row must overflow. */
    mustOverflow: boolean
}
const layouts: Layout[] = [
    {
        name: "sidebar",
        query: "mode=sidebar&width=623",
        detailPosition: "absolute",
        detailCovers: '[data-key="host-panel"]',
        mustOverflow: true,
    },
    { name: "popup", query: "mode=popup", detailPosition: "fixed", detailCovers: null, mustOverflow: false },
    // Inbox routes a session without a shell tab, so the board uses the popup fallback.
    { name: "Inbox", query: "mode=inbox", detailPosition: "fixed", detailCovers: null, mustOverflow: false },
]

/** Waits for the text and returns what the page shows, so a failure reports the actual page. */
async function pageText(host: DesktopGuiHost, expected: string, timeoutMs = 15000): Promise<string> {
    const deadline = Date.now() + timeoutMs
    let text = await host.evaluate<string>("document.body.innerText")
    while (!text.includes(expected) && Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 100))
        text = await host.evaluate<string>("document.body.innerText")
    }
    return text
}

async function saveScreenshot(host: DesktopGuiHost, name: string): Promise<void> {
    mkdirSync(artifactsDir, { recursive: true })
    writeFileSync(join(artifactsDir, `${name}.png`), Buffer.from(await host.screenshot(), "base64"))
}

const leafWithText = (text: string) =>
    `[...document.querySelectorAll("*")].find((el) => el.children.length === 0 && el.textContent === ${JSON.stringify(text)})`

type ColumnRow = {
    columns: number
    sameRow: boolean
    height: number
    overflowX: string
    overflows: boolean
}

// The column row is the closest common ancestor of two column headings. A card
// list inside one column also scrolls, so scroll styles cannot identify the row.
const columnRowProbe = `(() => {
  const backlog = ${leafWithText("Backlog")}
  const ready = ${leafWithText("Ready")}
  let row = backlog
  while (row && !row.contains(ready)) row = row.parentElement
  if (!row) return null
  const columns = [...row.children]
  const tops = columns.map((column) => Math.round(column.getBoundingClientRect().top))
  return {
    columns: columns.length,
    sameRow: tops.every((top) => top === tops[0]),
    height: row.getBoundingClientRect().height,
    overflowX: getComputedStyle(row).overflowX,
    overflows: row.scrollWidth > row.clientWidth,
  }
})()`

type Overlay = { position: string; covers: boolean }

// Clicks the card and reports the largest positioned element that the click
// added and that shows the task, so an already open host dialog never counts.
const openDetailProbe = (title: string, covers: string | null) => `(async () => {
  const positioned = () => [...document.querySelectorAll("*")].filter((el) => ["fixed", "absolute"].includes(getComputedStyle(el).position))
  const before = new Set(positioned())
  const card = ${leafWithText(title)}
  card.click()
  const area = (el) => el.getBoundingClientRect().width * el.getBoundingClientRect().height
  const deadline = Date.now() + 4000
  let overlay
  while (!overlay && Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, 100))
    overlay = positioned()
      .filter((el) => !before.has(el) && el.textContent.includes(${JSON.stringify(title)}))
      .sort((a, b) => area(b) - area(a))[0]
  }
  if (!overlay) return null
  const rect = overlay.getBoundingClientRect()
  const target = ${JSON.stringify(covers)}
  const bounds = target ? document.querySelector(target).getBoundingClientRect() : { width: innerWidth, height: innerHeight }
  return {
    position: getComputedStyle(overlay).position,
    covers: rect.width >= bounds.width * 0.9 && rect.height >= bounds.height * 0.9,
  }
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

        async function openBoard(query: string): Promise<string> {
            await host.navigate(`${server.url}/solid/?${query}`)
            return pageText(host, "Backlog alpha")
        }

        it.each(layouts)("mounts the Solid board with tagged tasks in the $name layout", async ({ query }) => {
            // Arrange
            server.clearRpcCalls()

            // Act
            const navigationError = await host.navigate(`${server.url}/solid/?${query}`).then(() => "", String)
            const text = await pageText(host, "Backlog alpha")

            // Assert
            expect(text).toContain("Backlog alpha")
            expect(navigationError).toBe("")
            expect(server.rpcCalls().some((call) => call.inner === "board_tasks")).toBe(true)
        })

        it.each(layouts)("keeps the Solid board inside the viewport in the $name layout", async ({ query }) => {
            // Arrange
            await openBoard(query)

            // Act
            const overflow = await host.evaluate<number>(
                "document.documentElement.scrollWidth - document.documentElement.clientWidth",
            )

            // Assert
            expect(overflow).toBeLessThanOrEqual(0)
        })

        it.each(layouts)(
            "keeps the board columns in one scrollable row in the $name layout",
            async ({ name, query, mustOverflow }) => {
                // Arrange
                await openBoard(query)
                await saveScreenshot(host, `${name}-board`)

                // Act
                const row = await host.evaluate<ColumnRow | null>(columnRowProbe)

                // Assert
                expect(row).not.toBeNull()
                expect(row!.columns).toBe(BOARD_COLUMNS.length)
                expect(row!.sameRow).toBe(true)
                expect(row!.height).toBeGreaterThanOrEqual(100)
                expect(["auto", "scroll"]).toContain(row!.overflowX)
                expect(row!.overflows || !mustOverflow).toBe(true)
            },
        )

        it.each(layouts)(
            "opens task detail as an overlay in the $name layout",
            async ({ name, query, detailPosition, detailCovers }) => {
                // Arrange
                await openBoard(query)

                // Act
                const overlay = await host.evaluate<Overlay | null>(openDetailProbe("Backlog alpha", detailCovers))

                // Assert
                await saveScreenshot(host, `${name}-detail`)
                expect(overlay).toEqual({ position: detailPosition, covers: true })
            },
        )
    },
    timeouts.testTimeoutMs,
)
