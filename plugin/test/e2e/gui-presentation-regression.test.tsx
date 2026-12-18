import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)

// True external-boundary integration regression tests: the actual packaged
// Fleet GUI modules run in a real Chromium browser through the owned host
// adapter and deterministic board port. The browser uses an isolated profile
// and never touches OpenCode layout state or drafts.sqlite (R-0016).

type ColumnProbe = {
    overflowX: string
    flexWrap: string
    scrollWidth: number
    clientWidth: number
    columns: Array<{ key: string; x: number; y: number; width: number }>
}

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
    columns
  }
})()`

async function openPanel(host: DesktopGuiHost, url: string): Promise<void> {
    await host.navigate(url)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

describe(
    "OpenCode Desktop Fleet GUI presentation regressions",
    () => {
        let populatedServer: PluginHostServer
        let blockedServer: PluginHostServer
        let host: DesktopGuiHost

        beforeAll(async () => {
            populatedServer = await startPluginHostServer()
            blockedServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "blocked" }) })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            if (host) await host.close()
            if (populatedServer) await populatedServer.close()
            if (blockedServer) await blockedServer.close()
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
