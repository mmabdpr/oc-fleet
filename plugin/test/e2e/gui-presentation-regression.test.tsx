import { mkdirSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort, type BoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)

// True external-boundary integration regression tests: the actual packaged
// Fleet GUI modules run in a real Chromium browser through the owned host
// adapter and deterministic board port. The browser uses an isolated profile
// and never touches OpenCode layout state or drafts.sqlite (R-0016).

type PerColumnProbe = {
    rowScrollTop: number
    windowInnerHeight: number
    columns: Array<{
        key: string
        overflowY: string
        scrollHeight: number
        clientHeight: number
        scrollTop: number
        headerY: number
        headerBottom: number
        headerLeft: number
        headerRight: number
    }>
    viewportWidth: number
}

type ColumnProbe = {
    overflowX: string
    flexWrap: string
    scrollWidth: number
    clientWidth: number
    overflowY: string
    scrollHeight: number
    clientHeight: number
    scrollTop: number
    documentScrollHeight: number
    windowInnerHeight: number
    columns: Array<{ key: string; x: number; y: number; width: number }>
}

// Brings the Done column into the horizontal viewport of the board row.
const SCROLL_DONE_INTO_VIEW = `(() => {
  document.querySelector('[data-key="fleet-column-done"]').scrollIntoView({ inline: "center", block: "nearest" })
  return true
})()`

const PER_COLUMN_PROBE = `(() => {
  const row = document.querySelector('[data-key="fleet-columns"]')
  const ids = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"]
  const columns = ids.map((id) => {
    const cards = document.querySelector('[data-key="fleet-column-cards-' + id + '"]')
    const header = document.querySelector('[data-key="fleet-column-header-' + id + '"]').getBoundingClientRect()
    return {
      key: "fleet-column-" + id,
      overflowY: getComputedStyle(cards).overflowY,
      scrollHeight: cards.scrollHeight,
      clientHeight: cards.clientHeight,
      scrollTop: cards.scrollTop,
      headerY: header.y,
      headerBottom: header.bottom,
      headerLeft: header.left,
      headerRight: header.right
    }
  })
  return { rowScrollTop: row.scrollTop, windowInnerHeight: window.innerHeight, viewportWidth: window.innerWidth, columns }
})()`

const COLUMN_LAYOUT_PROBE = `(() => {
  const row = document.querySelector('[data-key="fleet-columns"]')
  if (!row) return null
  const style = getComputedStyle(row)
  const keys = new Set(["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"])
  const columns = Array.from(document.querySelectorAll('[data-key^="fleet-column-"]'))
    .filter((el) => keys.has((el.dataset.key || "").slice("fleet-column-".length)))
    .map((el) => {
      const rect = el.getBoundingClientRect()
      return { key: el.dataset.key, x: rect.x, y: rect.y, width: rect.width }
    })
  return {
    overflowX: style.overflowX,
    flexWrap: style.flexWrap,
    scrollWidth: row.scrollWidth,
    clientWidth: row.clientWidth,
    overflowY: style.overflowY,
    scrollHeight: row.scrollHeight,
    clientHeight: row.clientHeight,
    scrollTop: row.scrollTop,
    documentScrollHeight: document.documentElement.scrollHeight,
    windowInnerHeight: window.innerHeight,
    columns
  }
})()`

// Short enough that three stacked backlog cards cannot fit under the header.
const SHORT_VIEWPORT_HEIGHT = 330

async function openPanel(host: DesktopGuiHost, url: string): Promise<void> {
    await host.navigate(url)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

const LONG_DONE_CARDS = 30

/** Populated board whose Done column holds many more cards than the others. */
function createLongDoneColumnPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if (method !== "board_tasks" || !Array.isArray(result) || result.length === 0) return result
            const extra = Array.from({ length: LONG_DONE_CARDS }, (_, index) => ({
                ...result[0],
                id: `T-09${String(index).padStart(2, "0")}`,
                title: `Done filler ${index}`,
                status: "done",
            }))
            return [...result, ...extra]
        },
    }
}

const LONG_DETAIL_LINES = 80

/** Keeps a rendered frame as reviewable evidence next to the other e2e artifacts. */
async function keepFrame(host: DesktopGuiHost, scenario: string, name: string): Promise<void> {
    const root =
        process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e")
    const dir = join(root, "dialog-scrolling", scenario)
    mkdirSync(dir, { recursive: true })
    writeFileSync(join(dir, `${name}.png`), Buffer.from(await host.screenshot(), "base64"))
}

// Lower element of a long task detail, and the frame that must reveal it.
const DETAIL_REACH_PROBE = `(() => {
  const body = document.querySelector('[data-key="fleet-detail-body"]') || document.querySelector('[data-key="fleet-detail"]')
  const title = document.querySelector('[data-key="fleet-detail-title"]').getBoundingClientRect()
  const lines = Array.from(document.querySelectorAll('[data-key^="fleet-detail-line-"]'))
  const last = lines[lines.length - 1]
  const lastRect = last.getBoundingClientRect()
  return { lineCount: lines.length, lastKey: last.dataset.key, titleTop: title.top, lastBottom: lastRect.bottom, windowInnerHeight: window.innerHeight, scrollTop: body.scrollTop }
})()`

type DetailReachProbe = {
    lineCount: number
    lastKey: string
    titleTop: number
    lastBottom: number
    windowInnerHeight: number
    scrollTop: number
}

/** Populated board whose task detail body is far taller than the dialog. */
function createLongDetailPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if (method !== "show" || typeof result !== "object" || result === null) return result
            const body = Array.from({ length: LONG_DETAIL_LINES }, (_, index) => `Detail line ${index}`).join("\n")
            return { ...result, body }
        },
    }
}

describe(
    "OpenCode Desktop Fleet GUI presentation regressions",
    () => {
        let populatedServer: PluginHostServer
        let blockedServer: PluginHostServer
        let longColumnServer: PluginHostServer
        let longDetailServer: PluginHostServer
        let host: DesktopGuiHost
        let shortHost: DesktopGuiHost

        beforeAll(async () => {
            populatedServer = await startPluginHostServer()
            blockedServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "blocked" }) })
            longColumnServer = await startPluginHostServer({ boardPort: createLongDoneColumnPort() })
            longDetailServer = await startPluginHostServer({ boardPort: createLongDetailPort() })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
            shortHost = await launchChromeGuiHost({
                timeoutMs: timeouts.launchTimeoutMs,
                height: SHORT_VIEWPORT_HEIGHT,
            })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            if (host) await host.close()
            if (shortHost) await shortHost.close()
            if (populatedServer) await populatedServer.close()
            if (blockedServer) await blockedServer.close()
            if (longColumnServer) await longColumnServer.close()
            if (longDetailServer) await longDetailServer.close()
        })

        it("keeps every board column side by side in a horizontally scrollable row", async () => {
            // Arrange
            await host.navigate(`${populatedServer.url}/?mode=side`)

            // Act
            await host.clickKey("host-command-open")

            // Assert
            await host.waitForKey("fleet-card-T-0101")
            const probe = await host.evaluate<ColumnProbe | null>(COLUMN_LAYOUT_PROBE)
            expect(probe).not.toBeNull()
            if (!probe) return
            expect(probe.columns).toHaveLength(7)
            expect(probe.overflowX).toBe("auto")
            expect(probe.flexWrap).toBe("nowrap")
            expect(probe.scrollWidth).toBeGreaterThan(probe.clientWidth)
            const baselineY = probe.columns[0].y
            for (const column of probe.columns) {
                expect(Math.abs(column.y - baselineY)).toBeLessThan(2)
                expect(Math.round(column.width)).toBe(230)
            }
            for (let index = 1; index < probe.columns.length; index += 1) {
                expect(probe.columns[index].x).toBeGreaterThan(probe.columns[index - 1].x)
            }
        })

        for (const mode of ["side", "popup", "inbox"] as const) {
            it(`does not scroll the board row vertically in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(shortHost, `${longColumnServer.url}/?mode=${mode}`)

                // Act
                const probe = await shortHost.evaluate<ColumnProbe | null>(COLUMN_LAYOUT_PROBE)

                // Assert
                expect(probe).not.toBeNull()
                if (!probe) return
                expect(probe.documentScrollHeight).toBeLessThanOrEqual(probe.windowInnerHeight)
                expect(probe.overflowY).toBe("hidden")
                expect(probe.scrollHeight).toBeLessThanOrEqual(probe.clientHeight)
                expect(probe.scrollTop).toBe(0)
                const tops = new Set(probe.columns.map((column) => Math.round(column.y)))
                expect(tops.size).toBe(1)
                const lefts = probe.columns.map((column) => column.x)
                expect(lefts).toEqual([...lefts].sort((a, b) => a - b))
                expect(new Set(lefts).size).toBe(lefts.length)
            })

            it(`wheels only the long column's cards and keeps headers in view in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(shortHost, `${longColumnServer.url}/?mode=${mode}`)
                await shortHost.evaluate<boolean>(SCROLL_DONE_INTO_VIEW)
                const before = await shortHost.evaluate<PerColumnProbe>(PER_COLUMN_PROBE)

                // Act
                await shortHost.wheelKey("fleet-column-cards-done", 400)

                // Assert
                await expect
                    .poll(async () => {
                        const probe = await shortHost.evaluate<PerColumnProbe>(PER_COLUMN_PROBE)
                        return probe.columns.find((column) => column.key === "fleet-column-done")?.scrollTop ?? 0
                    })
                    .toBeGreaterThan(0)
                const after = await shortHost.evaluate<PerColumnProbe>(PER_COLUMN_PROBE)
                expect(after.rowScrollTop).toBe(0)
                const scrolled = after.columns.filter((column) => column.scrollTop > 0)
                expect(scrolled.map((column) => column.key)).toEqual(["fleet-column-done"])
                const long = after.columns.find((column) => column.key === "fleet-column-done")
                expect(long?.overflowY).toBe("auto")
                expect(long?.scrollHeight).toBeGreaterThan(long?.clientHeight ?? 0)
                after.columns.forEach((column, index) => {
                    expect(column.headerY).toBe(before.columns[index].headerY)
                })
                const inView = (column: PerColumnProbe["columns"][number]) =>
                    column.headerRight > 0 &&
                    column.headerLeft < after.viewportWidth &&
                    column.headerY >= 0 &&
                    column.headerBottom <= after.windowInnerHeight
                expect(inView(after.columns.find((column) => column.key === "fleet-column-done")!)).toBe(true)
                const neighbours = after.columns.filter(
                    (column) => column.key !== "fleet-column-done" && inView(column),
                )
                expect(neighbours.length).toBeGreaterThan(0)
                neighbours.forEach((column) => {
                    expect(column.scrollTop).toBe(0)
                    expect(column.headerY).toBe(before.columns[after.columns.indexOf(column)].headerY)
                })
            })
        }

        it("opens task detail in a host dialog overlay while keeping the board behind", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)

            // Act
            await host.clickKey("fleet-card-T-0101")

            // Assert
            await host.waitForKey("host-dialog-task", 4000)
            await host.waitForKey("fleet-detail-title")
            await expect.poll(() => host.text("fleet-detail-title")).toBe("Backlog alpha")
            expect(await host.exists("fleet-detail")).toBe(true)
            expect(await host.exists("fleet-columns")).toBe(true)
            expect(await host.exists("fleet-rules-panel")).toBe(false)
        })

        for (const mode of ["side", "popup", "inbox"] as const) {
            it(`reaches the end of a long task detail by wheel in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(host, `${longDetailServer.url}/?mode=${mode}`)
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("fleet-detail-title")
                await host.waitForKey(`fleet-detail-line-description-${LONG_DETAIL_LINES - 1}`)
                const before = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                expect(before, JSON.stringify(before)).toMatchObject({ lineCount: expect.any(Number) })
                expect(before.lastBottom, JSON.stringify(before)).toBeGreaterThan(before.windowInnerHeight)

                await keepFrame(host, `task-detail-${mode}`, "opened")

                // Act
                for (let step = 0; step < 40; step += 1) await host.wheelKey("fleet-detail-body", 600)

                await keepFrame(host, `task-detail-${mode}`, "scrolled")

                // Assert
                await expect
                    .poll(async () => {
                        const probe = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                        return probe.lastBottom <= probe.windowInnerHeight
                    })
                    .toBe(true)
                const after = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                expect(after.titleTop).toBeGreaterThanOrEqual(0)
            })
        }

        it("renders standard and risky indicators with distinct semantic colors", async () => {
            // Arrange
            await openPanel(host, `${blockedServer.url}/?mode=side`)

            // Act
            const colors = await host.evaluate<{ standard: string; risky: string; badge: string }>(
                `(() => {
                  const color = (key) => {
                    const el = document.querySelector('[data-key="' + key + '"]')
                    return el ? getComputedStyle(el).color : ""
                  }
                  const badge = document.querySelector('[data-key="fleet-card-badge-risk-T-0101"]')
                  return {
                    standard: color("fleet-card-risk-T-0101"),
                    risky: color("fleet-card-risk-T-0301"),
                    badge: badge ? getComputedStyle(badge).borderTopWidth : ""
                  }
                })()`,
            )

            // Assert
            expect(colors.standard).toBe("rgb(77, 163, 255)")
            expect(colors.risky).toBe("rgb(224, 108, 117)")
            expect(colors.badge).toBe("1px")
        })
    },
    timeouts.testTimeoutMs,
)
