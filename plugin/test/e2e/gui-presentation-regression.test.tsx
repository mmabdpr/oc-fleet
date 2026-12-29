import { mkdirSync, readFileSync, writeFileSync } from "node:fs"
import { runInNewContext } from "node:vm"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort, createRichDetailPort, type BoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"
import { analyzeGuiLayout, GUI_GEOMETRY_EXPRESSION, type VisualGeometry } from "./harness/visual-layout.ts"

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
    geometry: ShortWindowGeometry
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
    rowScrollLeft: number
    columns: Array<{ key: string; x: number; y: number; width: number; height: number }>
    scrollCue: {
        text: string
        insideScroller: boolean
        width: number
        height: number
        top: number
        bottom: number
    } | null
    geometry: ShortWindowGeometry
    layout: VisualGeometry
    controls: Array<{ key: string; present: boolean; display: string; height: number }>
    lists: Array<{ key: string; display: string; overflowY: string; clientHeight: number; scrollHeight: number }>
    panel: { overflowY: string; clientHeight: number; scrollHeight: number; scrollTop: number }
}

type ShortWindowGeometry = {
    window: { innerWidth: number; innerHeight: number }
    document: { scrollHeight: number; clientHeight: number }
    shell: Record<string, unknown> | null
    commandBar: Record<string, unknown> | null
    panel: Record<string, unknown> | null
    boardRoot: Record<string, unknown> | null
    row: Record<string, unknown> | null
    columnHeader: Record<string, unknown> | null
    doneList: Record<string, unknown> | null
    wheelPoint: { x: number; y: number; hitKey: string; hitInsideDone: boolean; hitPath: string[] }
    doneScrollTop: number
    rowScrollTop: number
}

// Writes a rendered frame next to the other e2e artifacts for visual review.
async function keepFrame(host: DesktopGuiHost, mode: string, name: string): Promise<void> {
    const root =
        process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e")
    const dir = join(root, "short-window", mode)
    mkdirSync(dir, { recursive: true })
    writeFileSync(join(dir, `${name}.png`), Buffer.from(await host.screenshot(), "base64"))
}

// Brings the Done column into the horizontal viewport of the board row.
const SCROLL_DONE_INTO_VIEW = `(() => {
  document.querySelector('[data-key="fleet-column-done"]').scrollIntoView({ inline: "center", block: "nearest" })
  return true
})()`

const SHORT_WINDOW_GEOMETRY_FN = `() => {
  const query = (key) => document.querySelector('[data-key="' + key + '"]')
  const measure = (el) => {
    if (!el) return null
    const rect = el.getBoundingClientRect()
    const style = getComputedStyle(el)
    return {
      key: el.dataset.key || el.tagName,
      x: rect.x,
      y: rect.y,
      width: rect.width,
      height: rect.height,
      clientHeight: el.clientHeight,
      scrollHeight: el.scrollHeight,
      clientWidth: el.clientWidth,
      scrollWidth: el.scrollWidth,
      overflowX: style.overflowX,
      overflowY: style.overflowY,
      scrollTop: el.scrollTop
    }
  }
  const shell = query("host-shell")
  const row = query("fleet-columns")
  const done = query("fleet-column-cards-done")
  const doneRect = done ? done.getBoundingClientRect() : null
  const x = doneRect ? doneRect.left + doneRect.width / 2 : 0
  const y = doneRect ? doneRect.top + doneRect.height / 2 : 0
  const hit = doneRect ? document.elementFromPoint(x, y) : null
  const path = []
  for (let el = hit; el && path.length < 8; el = el.parentElement) {
    path.push(el.dataset && el.dataset.key ? el.dataset.key : el.tagName)
  }
  return {
    window: { innerWidth: window.innerWidth, innerHeight: window.innerHeight },
    document: { scrollHeight: document.documentElement.scrollHeight, clientHeight: document.documentElement.clientHeight },
    shell: measure(shell),
    commandBar: measure(query("host-commands")),
    panel: measure(query("host-panel") || query("host-dialog-board")),
    boardRoot: measure(query("fleet-panel")),
    row: measure(row),
    columnHeader: measure(query("fleet-column-header-done")),
    doneList: measure(done),
    wheelPoint: {
      x,
      y,
      hitKey: hit && hit.dataset && hit.dataset.key ? hit.dataset.key : hit ? hit.tagName : "",
      hitInsideDone: Boolean(done && hit && (hit === done || done.contains(hit))),
      hitPath: path
    },
    doneScrollTop: done ? done.scrollTop : 0,
    rowScrollTop: row ? row.scrollTop : 0
  }
}`

const PER_COLUMN_PROBE = `(() => {
  const geometry = (${SHORT_WINDOW_GEOMETRY_FN})()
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
  return { rowScrollTop: row.scrollTop, windowInnerHeight: window.innerHeight, viewportWidth: window.innerWidth, columns, geometry }
})()`

const COLUMN_LAYOUT_PROBE = `(() => {
  const geometry = (${SHORT_WINDOW_GEOMETRY_FN})()
  const row = document.querySelector('[data-key="fleet-columns"]')
  if (!row) return null
  const style = getComputedStyle(row)
  const keys = new Set(["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"])
  const columns = Array.from(document.querySelectorAll('[data-key^="fleet-column-"]'))
    .filter((el) => keys.has((el.dataset.key || "").slice("fleet-column-".length)))
    .map((el) => {
      const rect = el.getBoundingClientRect()
      return { key: el.dataset.key, x: rect.x, y: rect.y, width: rect.width, height: rect.height }
    })
  const cue = document.querySelector('[data-key="fleet-scroll-cue"]')
  const cueRect = cue ? cue.getBoundingClientRect() : null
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
    rowScrollLeft: row.scrollLeft,
    columns,
    scrollCue: cue && cueRect ? {
      text: (cue.textContent || "").trim(),
      insideScroller: row.contains(cue),
      width: cueRect.width,
      height: cueRect.height,
      top: cueRect.top,
      bottom: cueRect.bottom
    } : null,
    geometry,
    layout: ${GUI_GEOMETRY_EXPRESSION},
    controls: ["fleet-lanes", "fleet-toolbar", "fleet-footer", "fleet-header", "fleet-load"].map((key) => {
      const el = document.querySelector('[data-key="' + key + '"]')
      const rect = el ? el.getBoundingClientRect() : null
      return { key, present: Boolean(el), display: el ? getComputedStyle(el).display : "", height: rect ? rect.height : 0 }
    }),
    lists: ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled"].map((id) => {
      const el = document.querySelector('[data-key="fleet-column-cards-' + id + '"]')
      return el ? { key: id, display: getComputedStyle(el).display, overflowY: getComputedStyle(el).overflowY, clientHeight: el.clientHeight, scrollHeight: el.scrollHeight } : { key: id, display: "", overflowY: "", clientHeight: 0, scrollHeight: 0 }
    }),
    panel: (() => {
      const el = document.querySelector('[data-key="fleet-panel"]')
      return el ? { overflowY: getComputedStyle(el).overflowY, clientHeight: el.clientHeight, scrollHeight: el.scrollHeight, scrollTop: el.scrollTop } : { overflowY: "", clientHeight: 0, scrollHeight: 0, scrollTop: 0 }
    })()
  }
})()`

const LANE_STRIP_PROBE = `(() => {
  const strip = document.querySelector('[data-key="fleet-lanes"]')
  if (!strip) return null
  const style = getComputedStyle(strip)
  const lanes = Array.from(strip.children)
    .filter((el) => (el.dataset.key || "").startsWith("fleet-lane-"))
    .map((el) => {
      const rect = el.getBoundingClientRect()
      return { key: el.dataset.key, text: (el.textContent || "").trim(), x: rect.x, y: rect.y, width: rect.width }
    })
  return {
    flexWrap: style.flexWrap,
    overflowX: style.overflowX,
    overflowY: style.overflowY,
    gap: style.gap,
    scrollWidth: strip.scrollWidth,
    clientWidth: strip.clientWidth,
    lanes,
  }
})()`

// Short enough that three stacked backlog cards cannot fit under the header.
const SHORT_VIEWPORT_HEIGHT = 330

function loadDesignTokens(): { roles: { dark: Record<string, string> } } {
    const source = readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), "../../gui/board-model.js"), "utf8")
    const box: { exports: unknown } = { exports: {} }
    runInNewContext(source, { module: box, exports: box.exports })
    return (box.exports as { PANEL_DESIGN_TOKENS: { roles: { dark: Record<string, string> } } }).PANEL_DESIGN_TOKENS
}

const designTokens = loadDesignTokens()

function oklchHex(value: string): string {
    const match = /oklch\(\s*([\d.]+)\s+([\d.]+)\s+([\d.]+)\s*\)/.exec(value)
    if (!match) throw new Error(`not an oklch color: ${value}`)
    const lightness = Number(match[1])
    const chroma = Number(match[2])
    const hue = (Number(match[3]) * Math.PI) / 180
    const a = chroma * Math.cos(hue)
    const b = chroma * Math.sin(hue)
    const l = (lightness + 0.3963377774 * a + 0.2158037573 * b) ** 3
    const m = (lightness - 0.1055613458 * a - 0.0638541728 * b) ** 3
    const s = (lightness - 0.0894841775 * a - 1.291485548 * b) ** 3
    const channels = [
        4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
        -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
        -0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s,
    ]
    const gamma = (channel: number) => {
        const clamped = Math.max(0, Math.min(1, channel))
        return clamped <= 0.0031308 ? 12.92 * clamped : 1.055 * clamped ** (1 / 2.4) - 0.055
    }
    return `#${channels
        .map((channel) =>
            Math.round(gamma(channel) * 255)
                .toString(16)
                .padStart(2, "0"),
        )
        .join("")}`
}

async function interactionProbe(
    host: DesktopGuiHost,
    key: string,
): Promise<{
    backgroundColor: string
    borderTopColor: string
    color: string
    outlineStyle: string
    outlineWidth: string
    outlineColor: string
}> {
    return host.evaluate<{
        backgroundColor: string
        borderTopColor: string
        color: string
        outlineStyle: string
        outlineWidth: string
        outlineColor: string
    }>(`(() => {
      const el = document.querySelector('[data-key="${key}"]')
      if (!el) throw new Error("missing ${key}")
      const style = getComputedStyle(el)
      return {
        backgroundColor: style.backgroundColor,
        borderTopColor: style.borderTopColor,
        color: style.color,
        outlineStyle: style.outlineStyle,
        outlineWidth: style.outlineWidth,
        outlineColor: style.outlineColor,
      }
    })()`)
}

async function scrollColumnsIntoView(host: DesktopGuiHost): Promise<void> {
    await host.evaluate<boolean>(
        `(() => {
      const columns = document.querySelector('[data-key="fleet-columns"]')
      if (!columns) throw new Error("missing fleet-columns")
      columns.scrollIntoView({ block: "nearest", inline: "nearest" })
      return true
    })()`,
    )
}

async function openPanel(host: DesktopGuiHost, url: string): Promise<void> {
    await host.navigate(url)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

async function openBoardView(host: DesktopGuiHost, url: string): Promise<void> {
    await openPanel(host, url)
    await host.clickKey("fleet-view-board")
    await host.waitForKey("fleet-columns")
    await host.waitForKey("fleet-column-cards-done")
}

function initialLaneBounds(probe: ColumnProbe): {
    left: number
    right: number
    visible: ColumnProbe["columns"]
    partial: ColumnProbe["columns"]
    offscreen: ColumnProbe["columns"]
} {
    const row = probe.layout.elements.find((element) => element.key === "fleet-columns")
    if (!row) throw new Error("fleet-columns geometry is missing")
    const left = row.rect.x
    const right = left + (row.clientWidth > 0 ? row.clientWidth : row.rect.width)
    const visible = probe.columns.filter((column) => column.x < right - 1)
    const partial = visible.filter((column) => column.x < left - 1 || column.x + column.width > right + 1)
    const offscreen = probe.columns.filter((column) => column.x >= right - 1)
    return { left, right, visible, partial, offscreen }
}

const REACH_FINAL_LANE = `(() => {
  const row = document.querySelector('[data-key="fleet-columns"]')
  const box = row.getBoundingClientRect()
  row.scrollLeft = row.scrollWidth
  const cancelled = document.querySelector('[data-key="fleet-column-cancelled"]').getBoundingClientRect()
  return {
    scrollLeft: row.scrollLeft,
    maxScroll: row.scrollWidth - row.clientWidth,
    boxLeft: box.x,
    boxRight: box.x + row.clientWidth,
    cancelledLeft: cancelled.x,
    cancelledRight: cancelled.right
  }
})()`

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

function createPopulatedOwnerPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if ((method !== "board_tasks" && method !== "list") || !Array.isArray(result)) return result
            return result.map((entry) => {
                if (!entry || typeof entry !== "object") return entry
                const id = (entry as { id?: unknown }).id
                return id === "T-0103" ? { ...entry, owner: "orchestrator-with-a-long-name" } : entry
            })
        },
    }
}

function createDeliveryTaskPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if (method !== "show" || params?.id !== "T-0102") return result
            if (typeof result !== "object" || result === null) return result
            return {
                ...(result as Record<string, unknown>),
                delivery: {
                    checks_state: "success",
                    checks_passing: 2,
                    checks_total: 3,
                    checks_pending: 0,
                    checks_failing: 1,
                    review_state: "fleet_approved",
                    merged: true,
                    base_branch: "dev",
                },
            }
        },
    }
}

function createLongContextPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            if (method === "context") {
                return { text: Array.from({ length: 30 }, (_, index) => `Context line ${index}`).join("\n") }
            }
            return base.call(method, params)
        },
    }
}

describe(
    "OpenCode Desktop Fleet GUI presentation regressions",
    () => {
        let populatedServer: PluginHostServer
        let richDetailServer: PluginHostServer
        let blockedServer: PluginHostServer
        let longColumnServer: PluginHostServer
        let deliveryServer: PluginHostServer
        let longContextServer: PluginHostServer
        let host: DesktopGuiHost
        let shortHost: DesktopGuiHost

        beforeAll(async () => {
            populatedServer = await startPluginHostServer({ boardPort: createPopulatedOwnerPort() })
            richDetailServer = await startPluginHostServer({ boardPort: createRichDetailPort() })
            blockedServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "blocked" }) })
            longColumnServer = await startPluginHostServer({ boardPort: createLongDoneColumnPort() })
            deliveryServer = await startPluginHostServer({ boardPort: createDeliveryTaskPort() })
            longContextServer = await startPluginHostServer({ boardPort: createLongContextPort() })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
            shortHost = await launchChromeGuiHost({
                timeoutMs: timeouts.launchTimeoutMs,
                height: SHORT_VIEWPORT_HEIGHT,
                viewport: { width: 1280, height: SHORT_VIEWPORT_HEIGHT },
            })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            if (host) await host.close()
            if (shortHost) await shortHost.close()
            if (populatedServer) await populatedServer.close()
            if (richDetailServer) await richDetailServer.close()
            if (blockedServer) await blockedServer.close()
            if (longColumnServer) await longColumnServer.close()
            if (deliveryServer) await deliveryServer.close()
            if (longContextServer) await longContextServer.close()
        })

        it("keeps every board column side by side in a horizontally scrollable row", async () => {
            // Arrange
            await host.navigate(`${populatedServer.url}/?mode=side`)
            await host.waitForKey("host-command-open")
            await host.clickKey("host-command-open")
            await host.waitForKey("fleet-card-T-0101")

            // Act
            await host.clickKey("fleet-view-board")
            await host.waitForKey("fleet-columns")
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
                expect(Math.round(column.width)).toBe(289)
            }
            for (let index = 1; index < probe.columns.length; index += 1) {
                expect(probe.columns[index].x).toBeGreaterThan(probe.columns[index - 1].x)
            }
            expect(probe.rowScrollLeft).toBe(0)
            const lanes = initialLaneBounds(probe)
            expect(lanes.partial).toEqual([])
            expect(lanes.visible).toHaveLength(2)
            for (const column of lanes.visible) {
                expect(column.x).toBeGreaterThanOrEqual(lanes.left - 1)
                expect(column.x + column.width).toBeLessThanOrEqual(lanes.right + 1)
            }
            expect(lanes.offscreen.length).toBeGreaterThan(0)
            expect(analyzeGuiLayout(probe.layout)).toEqual([])
        })

        it("keeps the lane strip on one horizontal scrollable row including Archived", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)

            // Act
            const probe = await host.evaluate<{
                flexWrap: string
                overflowX: string
                overflowY: string
                gap: string
                scrollWidth: number
                clientWidth: number
                lanes: Array<{ key: string; text: string; x: number; y: number; width: number }>
            } | null>(LANE_STRIP_PROBE)

            // Assert
            expect(probe).not.toBeNull()
            if (!probe) return
            expect(probe.flexWrap).toBe("nowrap")
            expect(probe.overflowX).toBe("auto")
            expect(probe.overflowY).toBe("hidden")
            expect(probe.gap).toBe("8px")
            expect(probe.lanes.map((lane) => lane.key)).toEqual([
                "fleet-lane-all",
                "fleet-lane-doing",
                "fleet-lane-review",
                "fleet-lane-blocked",
                "fleet-lane-ready",
                "fleet-lane-backlog",
                "fleet-lane-done",
                "fleet-lane-cancelled",
                "fleet-lane-archived",
            ])
            expect(probe.lanes.at(-1)?.text).toBe("Archived")
            const baselineY = probe.lanes[0]?.y ?? 0
            for (const lane of probe.lanes) {
                expect(Math.abs(lane.y - baselineY)).toBeLessThan(2)
                expect(lane.width).toBeGreaterThan(0)
            }
            for (let index = 1; index < probe.lanes.length; index += 1) {
                expect(probe.lanes[index].x).toBeGreaterThan(probe.lanes[index - 1].x)
            }
        })

        it("applies the reviewed type scale, spacing, surface, header, notice, and toolbar hierarchy in the rendered panel", async () => {
            // Arrange
            await openBoardView(host, `${populatedServer.url}/?mode=side`)

            // Act
            const probe = await host.evaluate<{
                title: { size: string; weight: string; lineHeight: string }
                footer: { size: string; weight: string; lineHeight: string }
                header: { gap: string; keys: string[]; labels: string[]; minHeight: number }
                notice: { keys: string[]; labels: string[]; title: { size: string; weight: string } }
                toolbar: { gap: string; keys: string[]; labels: string[]; minHeight: number }
                columns: { gap: string; headerGap: string }
                list: { gap: string; padding: string }
                column: { gap: string }
                card: { gap: string; padding: string; radius: string; borderWidth: string; borderStyle: string }
                cardTitle: { size: string; weight: string; lineHeight: string }
                cardId: { size: string; lineHeight: string }
                cardTop: { gap: string }
            }>(
                `(() => {
                  const byKey = (key) => document.querySelector('[data-key="' + key + '"]')
                  const style = (el) => (el ? getComputedStyle(el) : null)
                  const font = (el) => ({
                    size: style(el)?.fontSize || "",
                    weight: style(el)?.fontWeight || "",
                    lineHeight: style(el)?.lineHeight || "",
                  })
                  const buttons = (el) => (el ? Array.from(el.querySelectorAll("button")) : [])
                  const keys = (el) => (el ? Array.from(el.children).map((child) => child.dataset.key || child.tagName) : [])
                  const header = byKey("fleet-header")
                  const headerButtons = buttons(header)
                  const notice = byKey("fleet-notice")
                  const toolbar = byKey("fleet-toolbar")
                  const toolbarButtons = buttons(toolbar)
                  const card = byKey("fleet-card-T-0101")
                  const cardStyle = style(card)
                  return {
                    title: font(byKey("fleet-title")),
                    footer: font(byKey("fleet-footer-version")),
                    header: {
                      gap: style(header)?.gap || "",
                      keys: keys(header),
                      labels: headerButtons.map((el) => (el.textContent || "").trim()),
                      minHeight: headerButtons[0] ? headerButtons[0].getBoundingClientRect().height : 0,
                    },
                    notice: {
                      keys: keys(notice),
                      labels: buttons(notice).map((el) => (el.textContent || "").trim()),
                      title: font(byKey("fleet-notice-title")),
                    },
                    toolbar: {
                      gap: style(toolbar)?.gap || "",
                      keys: keys(toolbar),
                      labels: toolbarButtons.map((el) => (el.textContent || "").trim()),
                      minHeight: toolbarButtons[0] ? toolbarButtons[0].getBoundingClientRect().height : 0,
                    },
                    columns: {
                      gap: style(byKey("fleet-columns"))?.gap || "",
                      headerGap: style(byKey("fleet-column-header-ready"))?.gap || "",
                    },
                    list: {
                      gap: style(byKey("fleet-column-cards-ready"))?.gap || "",
                      padding: style(byKey("fleet-column-cards-ready"))?.padding || "",
                    },
                    column: { gap: style(byKey("fleet-column-ready"))?.gap || "" },
                    card: {
                      gap: cardStyle?.gap || "",
                      padding: cardStyle?.padding || "",
                      radius: cardStyle?.borderRadius || "",
                      borderWidth: cardStyle?.borderTopWidth || "",
                      borderStyle: cardStyle?.borderTopStyle || "",
                    },
                    cardTitle: font(byKey("fleet-card-title-T-0101")),
                    cardId: font(byKey("fleet-card-id-T-0101")),
                    cardTop: { gap: style(byKey("fleet-card-top-T-0101"))?.gap || "" },
                  }
                })()`,
            )

            // Assert
            expect(probe.title).toEqual({ size: "20px", weight: "600", lineHeight: "24px" })
            expect(probe.footer).toEqual({ size: "12px", weight: "400", lineHeight: "18px" })
            expect(probe.header.gap).toBe("8px")
            expect(probe.header.minHeight).toBeGreaterThanOrEqual(40)
            expect(probe.header.keys).toEqual([
                "fleet-title",
                "fleet-loop",
                "fleet-load",
                "fleet-refresh",
                "fleet-switch-view",
                "fleet-fleet-actions",
                "fleet-add",
            ])
            expect(probe.header.labels).toEqual(expect.arrayContaining(["Refresh", "Fleet actions", "Add task"]))
            expect(probe.notice.title).toEqual({ size: "14px", weight: "600", lineHeight: "20px" })
            expect(probe.notice.labels).toContain("Run tick")
            expect(probe.toolbar.gap).toBe("8px")
            expect(probe.toolbar.minHeight).toBeGreaterThanOrEqual(40)
            expect(probe.toolbar.keys).toEqual([
                "fleet-search",
                "fleet-filter",
                "fleet-sort",
                "fleet-view-list",
                "fleet-view-board",
            ])
            expect(probe.toolbar.labels).toEqual(expect.arrayContaining(["Search", "Filter", "List", "Board"]))
            expect(probe.columns.gap).toBe("12px")
            expect(probe.columns.headerGap).toBe("4px")
            expect(probe.list).toEqual({ gap: "4px", padding: "4px" })
            expect(probe.column.gap).toBe("4px")
            expect(probe.card).toEqual({
                gap: "4px",
                padding: "12px",
                radius: "8px",
                borderWidth: "1px",
                borderStyle: "solid",
            })
            expect(probe.cardTitle).toEqual({ size: "14px", weight: "600", lineHeight: "20px" })
            expect(probe.cardId).toEqual({ size: "12px", weight: "600", lineHeight: "18px" })
            expect(probe.cardTop.gap).toBe("8px")
        })

        it("applies the mockup detail title, metadata, and section hierarchy in the task dialog", async () => {
            // Arrange
            await openPanel(host, `${richDetailServer.url}/?mode=side`)
            await host.clickKey("fleet-card-T-0102")
            await host.waitForKey("fleet-detail-title", 4000)
            await host.waitForKey("fleet-detail-status", 4000)

            // Act
            const probe = await host.evaluate<{
                title: { size: string; weight: string; lineHeight: string }
                status: { size: string; lineHeight: string }
                nextCard: { radius: string; borderWidth: string; padding: string }
                metaLabel: { size: string; color: string; lineHeight: string }
                sectionHeading: { size: string; weight: string; color: string; lineHeight: string }
                description: { size: string; lineHeight: string }
                dialogGap: string
                bodyGap: string
            }>(
                `(() => {
                  const byKey = (key) => document.querySelector('[data-key="' + key + '"]')
                  const style = (el) => (el ? getComputedStyle(el) : null)
                  const font = (el) => ({
                    size: style(el)?.fontSize || "",
                    weight: style(el)?.fontWeight || "",
                    color: style(el)?.color || "",
                    lineHeight: style(el)?.lineHeight || "",
                  })
                  return {
                    title: font(byKey("fleet-detail-title")),
                    status: font(byKey("fleet-detail-status")),
                    nextCard: {
                      radius: style(byKey("fleet-detail-next-card"))?.borderRadius || "",
                      borderWidth: style(byKey("fleet-detail-next-card"))?.borderTopWidth || "",
                      padding: style(byKey("fleet-detail-next-card"))?.padding || "",
                    },
                    metaLabel: font(byKey("fleet-detail-meta-label-0")),
                    sectionHeading: font(byKey("fleet-detail-section-description")),
                    description: font(byKey("fleet-detail-line-description-0")),
                    dialogGap: style(byKey("fleet-detail"))?.gap || "",
                    bodyGap: style(byKey("fleet-detail-body"))?.gap || "",
                  }
                })()`,
            )

            // Assert
            expect(probe.title).toEqual({
                size: "25px",
                weight: "600",
                color: "rgb(234, 239, 245)",
                lineHeight: "30px",
            })
            expect(probe.status).toEqual({
                size: "12px",
                weight: "400",
                color: "rgb(234, 239, 245)",
                lineHeight: "18px",
            })
            expect(probe.nextCard).toEqual({ radius: "8px", borderWidth: "1px", padding: "12px" })
            expect(probe.metaLabel).toEqual({
                size: "12px",
                weight: "400",
                color: "rgb(181, 191, 203)",
                lineHeight: "18px",
            })
            expect(probe.sectionHeading).toEqual({
                size: "14px",
                weight: "600",
                color: "rgb(181, 191, 203)",
                lineHeight: "20px",
            })
            expect(probe.description).toEqual({
                size: "14px",
                weight: "400",
                color: "rgb(234, 239, 245)",
                lineHeight: "20px",
            })
            expect(probe.dialogGap).toBe("16px")
            expect(probe.bodyGap).toBe("16px")
        })

        it("applies the reviewed default interaction state in the browser", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)

            // Act
            const style = await interactionProbe(host, "fleet-add")

            // Assert
            expect(style).toMatchObject({
                backgroundColor: "rgb(25, 32, 42)",
                borderTopColor: "rgb(112, 130, 152)",
                color: "rgb(234, 239, 245)",
                outlineStyle: "none",
            })
        })

        it("applies the reviewed active interaction state while pressed", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)
            await host.pressKey("fleet-add")
            try {
                // Act
                const style = await interactionProbe(host, "fleet-add")

                // Assert
                expect(style.backgroundColor).toBe("rgb(26, 46, 76)")
                expect(style.borderTopColor).toBe("rgb(0, 97, 216)")
            } finally {
                await host.releaseKey("fleet-add")
            }
        })

        it("applies the reviewed hover interaction state after release", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)
            await host.pressKey("fleet-add")

            // Act
            await host.releaseKey("fleet-add")

            // Assert
            await expect
                .poll(async () => (await interactionProbe(host, "fleet-add")).backgroundColor)
                .toBe("rgb(33, 41, 53)")
            const hover = await interactionProbe(host, "fleet-add")
            expect(hover.backgroundColor).toBe("rgb(33, 41, 53)")
            expect(hover.borderTopColor).toBe("rgb(112, 130, 152)")
        })

        it("applies the reviewed focus interaction state on keyboard focus", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)
            await host.pressKeyboard("Home")

            // Act
            await host.focusKey("fleet-card-T-0101")

            // Assert
            const focus = await interactionProbe(host, "fleet-card-T-0101")
            expect(focus.outlineStyle).toBe("solid")
            expect(focus.outlineWidth).toBe("2px")
            expect(focus.outlineColor).toBe("rgb(106, 191, 255)")
        })

        it("renders the active detail tab in text-base 600 with text-weak 400 inactive tabs", async () => {
            // Arrange
            await openPanel(host, `${richDetailServer.url}/?mode=side`)
            await host.clickKey("fleet-card-T-0102")
            await host.waitForKey("fleet-detail-title", 4000)

            // Act
            const probe = await host.evaluate<{
                overview: { color: string; weight: string }
                reviews: { color: string; weight: string }
                tabs: Array<{ key: string; width: number; height: number }>
            }>(`(() => {
              const style = (key) => {
                const el = document.querySelector('[data-key="' + key + '"]')
                if (!el) throw new Error("missing " + key)
                const computed = getComputedStyle(el)
                return { color: computed.color, weight: computed.fontWeight }
              }
              const tabs = ["overview", "reviews", "activity", "files"].map((id) => {
                const rect = document.querySelector('[data-key="fleet-detail-tab-' + id + '"]').getBoundingClientRect()
                return { key: id, width: rect.width, height: rect.height }
              })
              return { overview: style("fleet-detail-tab-label-overview"), reviews: style("fleet-detail-tab-label-reviews"), tabs }
            })()`)

            // Assert
            expect(probe.overview).toEqual({ color: "rgb(234, 239, 245)", weight: "600" })
            expect(probe.reviews).toEqual({ color: "rgb(181, 191, 203)", weight: "400" })
            for (const tab of probe.tabs) {
                expect(tab.width, tab.key).toBeGreaterThanOrEqual(40)
                expect(tab.height, tab.key).toBeGreaterThanOrEqual(40)
            }
        })

        it("lays out detail properties in exactly two fixed columns", async () => {
            // Arrange
            await openPanel(host, `${richDetailServer.url}/?mode=side`)
            await host.clickKey("fleet-card-T-0102")
            await host.waitForKey("fleet-detail-properties", 4000)

            // Act
            const probe = await host.evaluate<{
                rows: Array<{ key: string; children: string[] }>
                columns: number[]
                firstRowWidths: number[]
            }>(`(() => {
              const grid = document.querySelector('[data-key="fleet-detail-properties"]')
              const rows = Array.from(grid.children).map((row) => ({
                key: row.dataset.key || "",
                children: Array.from(row.children).map((child) => child.dataset.key || ""),
              }))
              const metas = Array.from(grid.querySelectorAll('[data-key^="fleet-detail-meta-"]'))
                .filter((el) => /^(fleet-detail-meta-\\d+)$/.test(el.dataset.key || ""))
              const columns = [...new Set(metas.map((el) => Math.round(el.getBoundingClientRect().x)))]
              const first = grid.children[0]
              const firstRowWidths = first ? Array.from(first.children).map((el) => el.getBoundingClientRect().width) : []
              return { rows, columns, firstRowWidths }
            })()`)

            // Assert
            expect(probe.rows.length).toBeGreaterThan(1)
            expect(probe.rows[0]).toEqual({
                key: "fleet-detail-meta-row-0",
                children: ["fleet-detail-meta-0", "fleet-detail-meta-1"],
            })
            expect(probe.rows[1]).toEqual({
                key: "fleet-detail-meta-row-1",
                children: ["fleet-detail-meta-2", "fleet-detail-meta-3"],
            })
            for (const row of probe.rows) expect(row.children.length).toBeLessThanOrEqual(2)
            expect(probe.columns).toHaveLength(2)
            expect(probe.firstRowWidths).toHaveLength(2)
            expect(Math.abs(probe.firstRowWidths[0] - probe.firstRowWidths[1])).toBeLessThanOrEqual(1)
        })

        it("keeps glyph and wrapping title on one row in the narrow popup", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=popup&width=360`)

            // Act
            const probe = await host.evaluate<{
                flexWrap: string
                topScrollWidth: number
                topClientWidth: number
                glyph: { left: number; right: number; top: number; bottom: number }
                title: { left: number; right: number; top: number; bottom: number; width: number; height: number }
            }>(`(() => {
              const top = document.querySelector('[data-key="fleet-card-top-T-0103"]')
              const glyph = document.querySelector('[data-key="fleet-card-glyph-T-0103"]').getBoundingClientRect()
              const title = document.querySelector('[data-key="fleet-card-title-T-0103"]').getBoundingClientRect()
              const rect = (r) => ({ left: r.left, right: r.right, top: r.top, bottom: r.bottom })
              return {
                flexWrap: getComputedStyle(top).flexWrap,
                topScrollWidth: top.scrollWidth,
                topClientWidth: top.clientWidth,
                glyph: rect(glyph),
                title: { ...rect(title), width: title.width, height: title.height },
              }
            })()`)

            // Assert
            expect(probe.flexWrap).toBe("nowrap")
            expect(probe.topScrollWidth).toBeLessThanOrEqual(probe.topClientWidth + 1)
            expect(probe.glyph.right).toBeLessThanOrEqual(probe.title.left + 1)
            expect(probe.title.width).toBeGreaterThan(0)
            expect(probe.title.height).toBeGreaterThanOrEqual(20)
            const glyphCenter = (probe.glyph.top + probe.glyph.bottom) / 2
            expect(glyphCenter).toBeGreaterThanOrEqual(probe.title.top - 1)
            expect(glyphCenter).toBeLessThanOrEqual(probe.title.bottom + 1)
        })

        it("renders existing card flags without duplicating dependency metadata", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)

            // Act
            const probe = await host.evaluate<{ flags: string; deps: string }>(`(() => {
              const text = (key) => {
                const el = document.querySelector('[data-key="' + key + '"]')
                return el ? (el.textContent || "").trim() : ""
              }
              return { flags: text("fleet-card-flags-T-0103"), deps: text("fleet-card-deps-T-0103") }
            })()`)

            // Assert
            expect(probe.flags).toBe("orchestrator-with-a-long-name")
            expect(probe.deps).toBe("2 deps")
        })

        it("renders compact desktop icon controls at square 40x40px targets", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side&width=360`)

            // Act
            const controls = await host.evaluate<Array<{ key: string; width: number; height: number }>>(
                `["fleet-refresh", "fleet-switch-view", "fleet-fleet-actions", "fleet-add"].map((key) => {
                  const rect = document.querySelector('[data-key="' + key + '"]').getBoundingClientRect()
                  return { key, width: rect.width, height: rect.height }
                })`,
            )

            // Assert
            for (const control of controls) {
                expect(control.width, control.key).toBeGreaterThanOrEqual(40)
                expect(control.height, control.key).toBeGreaterThanOrEqual(40)
            }
        })

        it("renders every mobile detail tab at least 44x44px", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side&placement=mobile`)
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("fleet-detail-title", 4000)

            // Act
            const tabs = await host.evaluate<Array<{ key: string; width: number; height: number }>>(
                `["overview", "reviews", "activity", "files"].map((id) => {
                  const rect = document.querySelector('[data-key="fleet-detail-tab-' + id + '"]').getBoundingClientRect()
                  return { key: id, width: rect.width, height: rect.height }
                })`,
            )

            // Assert
            for (const tab of tabs) {
                expect(tab.width, tab.key).toBeGreaterThanOrEqual(44)
                expect(tab.height, tab.key).toBeGreaterThanOrEqual(44)
            }
        })

        it("renders delivery CI and Merge stages and omits the duplicate review summary in the task dialog", async () => {
            // Arrange
            await openPanel(host, `${deliveryServer.url}/?mode=side`)
            await host.clickKey("fleet-card-T-0102")
            await host.waitForKey("fleet-detail-title", 4000)
            await host.waitForKey("fleet-detail-status", 4000)
            await host.waitForKey("fleet-detail-stage-value-ci", 4000)

            // Act
            const probe = await host.evaluate<{
                ci: string
                merge: string
                ciColor: string
                reviewColor: string
                reviewSummaryCount: number
            }>(`(() => {
              const text = (key) => (document.querySelector('[data-key="' + key + '"]')?.textContent || "").trim()
              const color = (key) => {
                const el = document.querySelector('[data-key="' + key + '"]')
                return el ? getComputedStyle(el).color : ""
              }
              return {
                ci: text("fleet-detail-stage-value-ci"),
                merge: text("fleet-detail-stage-value-merge"),
                ciColor: color("fleet-detail-stage-marker-ci"),
                reviewColor: color("fleet-detail-stage-marker-review"),
                reviewSummaryCount: document.querySelectorAll('[data-key="fleet-detail-review-summary"]').length,
              }
            })()`)

            // Assert
            expect(probe.ci).toBe("2/3 success")
            expect(probe.merge).toBe("Merged")
            expect(probe.ciColor).toBe("rgb(124, 221, 147)")
            expect(probe.reviewColor).toBe("rgb(124, 221, 147)")
            expect(probe.reviewSummaryCount).toBe(0)
        })

        it("renders every mobile board button at least 44x44px", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side&placement=mobile`)

            // Act
            const buttons = await host.evaluate<Array<{ key: string; height: number; width: number }>>(
                `Array.from(document.querySelectorAll('[data-key="fleet-panel"] button')).map((el) => ({ key: el.dataset.key || "", height: el.getBoundingClientRect().height, width: el.getBoundingClientRect().width }))`,
            )

            // Assert
            expect(buttons.some((button) => button.key === "fleet-refresh")).toBe(true)
            for (const button of buttons) {
                expect(button.height, button.key).toBeGreaterThanOrEqual(44)
                expect(button.width, button.key).toBeGreaterThanOrEqual(44)
            }
        })

        it("renders every mobile detail dialog button at least 44x44px", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side&placement=mobile`)
            await host.clickKey("fleet-card-T-0101")
            await host.waitForKey("fleet-detail-title", 4000)

            // Act
            const buttons = await host.evaluate<Array<{ key: string; height: number; width: number }>>(
                `Array.from(document.querySelectorAll('[data-key="fleet-detail"] button')).map((el) => ({ key: el.dataset.key || "", height: el.getBoundingClientRect().height, width: el.getBoundingClientRect().width }))`,
            )

            // Assert
            expect(buttons.some((button) => button.key === "fleet-detail-close")).toBe(true)
            for (const button of buttons) {
                expect(button.height, button.key).toBeGreaterThanOrEqual(44)
                expect(button.width, button.key).toBeGreaterThanOrEqual(44)
            }
        })

        it("renders the mobile text dialog close button at least 44x44px", async () => {
            // Arrange
            await openPanel(host, `${longContextServer.url}/?mode=side&placement=mobile`)
            await host.clickKey("host-command-context")
            await host.waitForKey("fleet-text-close", 4000)

            // Act
            const buttons = await host.evaluate<Array<{ key: string; height: number; width: number }>>(
                `Array.from(document.querySelectorAll('[data-key="fleet-text"] button')).map((el) => ({ key: el.dataset.key || "", height: el.getBoundingClientRect().height, width: el.getBoundingClientRect().width }))`,
            )

            // Assert
            expect(buttons.some((button) => button.key === "fleet-text-close")).toBe(true)
            for (const button of buttons) {
                expect(button.height, button.key).toBeGreaterThanOrEqual(44)
                expect(button.width, button.key).toBeGreaterThanOrEqual(44)
            }
        })

        it("renders desktop board buttons at 40px tall", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)

            // Act
            const buttons = await host.evaluate<Array<{ key: string; height: number }>>(
                `Array.from(document.querySelectorAll('[data-key="fleet-panel"] button')).map((el) => ({ key: el.dataset.key || "", height: el.getBoundingClientRect().height }))`,
            )

            // Assert
            expect(buttons.some((button) => button.key === "fleet-refresh")).toBe(true)
            expect(buttons.some((button) => button.key === "fleet-view-board")).toBe(true)
            for (const button of buttons) expect(button.height, button.key).toBeGreaterThanOrEqual(40)
            expect(buttons.find((button) => button.key === "fleet-refresh")?.height).toBe(40)
        })

        for (const mode of ["side", "popup"] as const) {
            it(`keeps columns usable and reviewed controls visible in the ${mode} layout at short height`, async () => {
                // Arrange
                await openBoardView(shortHost, `${longColumnServer.url}/?mode=${mode}`)
                await scrollColumnsIntoView(shortHost)

                // Act
                const probe = await shortHost.evaluate<ColumnProbe | null>(COLUMN_LAYOUT_PROBE)

                // Assert
                expect(probe).not.toBeNull()
                if (!probe) return
                const diagnostic = JSON.stringify(probe.geometry)
                expect(probe.windowInnerHeight, diagnostic).toBe(SHORT_VIEWPORT_HEIGHT)
                expect(probe.documentScrollHeight, diagnostic).toBeLessThanOrEqual(probe.windowInnerHeight)
                expect(probe.panel.overflowY, diagnostic).toBe("auto")
                expect(probe.panel.scrollHeight, diagnostic).toBeGreaterThan(probe.panel.clientHeight)
                expect(probe.overflowY, diagnostic).toBe("hidden")
                expect(probe.clientHeight, diagnostic).toBeGreaterThan(0)
                expect(probe.scrollHeight, diagnostic).toBeLessThanOrEqual(probe.clientHeight)
                expect(probe.scrollTop, diagnostic).toBe(0)
                expect(probe.columns, diagnostic).toHaveLength(7)
                for (const column of probe.columns) {
                    expect(column.height, diagnostic).toBeGreaterThanOrEqual(192)
                    if (mode === "side") {
                        expect(Math.round(column.width), diagnostic).toBe(289)
                    } else {
                        expect(Math.abs(Math.round(column.width) - probe.clientWidth), diagnostic).toBeLessThanOrEqual(
                            1,
                        )
                    }
                }
                const tops = new Set(probe.columns.map((column) => Math.round(column.y)))
                expect(tops.size, diagnostic).toBe(1)
                const lefts = probe.columns.map((column) => column.x)
                expect(lefts, diagnostic).toEqual([...lefts].sort((a, b) => a - b))
                expect(new Set(lefts).size, diagnostic).toBe(lefts.length)
                for (const control of probe.controls) {
                    expect(control.present, control.key).toBe(true)
                    expect(control.display, control.key).not.toBe("none")
                    expect(control.height, control.key).toBeGreaterThan(0)
                }
                expect(probe.lists).toHaveLength(7)
                for (const list of probe.lists) {
                    expect(list.display, list.key).not.toBe("none")
                    expect(list.overflowY, list.key).toBe("auto")
                    expect(list.clientHeight, list.key).toBeGreaterThan(0)
                }
                expect(probe.lists.find((list) => list.key === "done")?.scrollHeight ?? 0).toBeGreaterThan(
                    probe.lists.find((list) => list.key === "done")?.clientHeight ?? 0,
                )
                const lanes = initialLaneBounds(probe)
                expect(lanes.partial, diagnostic).toEqual([])
                expect(lanes.visible, diagnostic).toHaveLength(mode === "side" ? 2 : 1)
                for (const column of lanes.visible) {
                    expect(column.x, diagnostic).toBeGreaterThanOrEqual(lanes.left - 1)
                    expect(column.x + column.width, diagnostic).toBeLessThanOrEqual(lanes.right + 1)
                }
                expect(lanes.offscreen.length, diagnostic).toBeGreaterThan(0)
                expect(probe.scrollCue, diagnostic).not.toBeNull()
                expect(probe.scrollCue?.text, diagnostic).toBe("Scroll sideways for more columns")
                expect(probe.scrollCue?.insideScroller, diagnostic).toBe(false)
                expect(probe.scrollCue?.width ?? 0, diagnostic).toBeGreaterThan(0)
                expect(probe.scrollCue?.height ?? 0, diagnostic).toBeGreaterThan(0)
                expect(probe.scrollCue?.top ?? -1, diagnostic).toBeGreaterThanOrEqual(0)
                expect(probe.scrollCue?.bottom ?? 0, diagnostic).toBeLessThanOrEqual(probe.windowInnerHeight)
                expect(analyzeGuiLayout(probe.layout), diagnostic).toEqual([])
            })

            it(`scrolls sideways to reach the final lane in the ${mode} layout`, async () => {
                // Arrange
                await openBoardView(host, `${populatedServer.url}/?mode=${mode}`)

                // Act
                const reached = await host.evaluate<{
                    scrollLeft: number
                    maxScroll: number
                    boxLeft: number
                    boxRight: number
                    cancelledLeft: number
                    cancelledRight: number
                }>(REACH_FINAL_LANE)

                // Assert
                expect(reached.maxScroll).toBeGreaterThan(0)
                expect(reached.scrollLeft).toBeGreaterThan(0)
                expect(Math.abs(reached.scrollLeft - reached.maxScroll)).toBeLessThanOrEqual(1)
                expect(reached.cancelledLeft).toBeGreaterThanOrEqual(reached.boxLeft - 1)
                expect(reached.cancelledRight).toBeLessThanOrEqual(reached.boxRight + 1)
            })

            it(`wheels only the long column's cards and keeps headers in view in the ${mode} layout`, async () => {
                // Arrange
                await openBoardView(shortHost, `${longColumnServer.url}/?mode=${mode}`)
                await shortHost.evaluate<boolean>(SCROLL_DONE_INTO_VIEW)
                const before = await shortHost.evaluate<PerColumnProbe>(PER_COLUMN_PROBE)
                const diagnostic = JSON.stringify(before.geometry)
                const doneBefore = before.columns.find((column) => column.key === "fleet-column-done")
                await keepFrame(shortHost, mode, "loaded")
                // A full-page screenshot resets inner scroll offsets, so restore the
                // Done column into view before dispatching the wheel gesture.
                await shortHost.evaluate<boolean>(SCROLL_DONE_INTO_VIEW)

                // Act
                await shortHost.wheelKey("fleet-column-cards-done", 400)

                // Assert
                expect(before.windowInnerHeight, diagnostic).toBe(SHORT_VIEWPORT_HEIGHT)
                expect(doneBefore?.overflowY, diagnostic).toBe("auto")
                expect(doneBefore?.clientHeight ?? 0, diagnostic).toBeGreaterThan(0)
                expect(doneBefore?.scrollHeight ?? 0, diagnostic).toBeGreaterThan(doneBefore?.clientHeight ?? 0)
                expect(doneBefore?.scrollTop ?? 0, diagnostic).toBe(0)
                expect(before.geometry.wheelPoint.hitInsideDone, diagnostic).toBe(true)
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
                expect(long?.clientHeight ?? 0).toBeGreaterThan(0)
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
                await keepFrame(shortHost, mode, "wheel-after")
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
            expect(await host.exists("fleet-list")).toBe(true)
            expect(await host.exists("fleet-rules-panel")).toBe(false)
        })

        it("resolves browser fixture colors from the reviewed PANEL_DESIGN_TOKENS dark roles", async () => {
            // Arrange
            await openPanel(host, `${populatedServer.url}/?mode=side`)
            const roles = designTokens.roles.dark
            const names = Object.keys(roles)

            // Act
            const variables = await host.evaluate<Record<string, string>>(`(() => {
              const style = getComputedStyle(document.documentElement)
              return Object.fromEntries(${JSON.stringify(names)}.map((name) => [name, style.getPropertyValue("--" + name).trim().toLowerCase()]))
            })()`)

            // Assert
            for (const name of names) {
                expect(variables[name], name).toBe(oklchHex(roles[name]))
            }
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
            expect(colors.standard).toBe("rgb(111, 200, 255)")
            expect(colors.risky).toBe("rgb(255, 141, 143)")
            expect(colors.badge).toBe("1px")
        })
    },
    timeouts.testTimeoutMs,
)
