import { mkdirSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort, type BoardDataPort } from "./harness/board-data.ts"
import { desktopGuiTimeouts, launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

const timeouts = desktopGuiTimeouts(30000)

// Polls until the keyed element leaves the page.
async function waitForGone(host: DesktopGuiHost, key: string, timeoutMs = 5000): Promise<boolean> {
    const deadline = Date.now() + timeoutMs
    while (Date.now() < deadline) {
        if (!(await host.exists(key))) return true
        await new Promise((resolve) => setTimeout(resolve, 50))
    }
    return !(await host.exists(key))
}

function ensure(condition: boolean, message: string): void {
    if (!condition) throw new Error(message)
}

// True external-boundary integration regression tests: the actual packaged
// Fleet GUI modules run in a real Chromium browser through the owned host
// adapter and deterministic board port. The browser uses an isolated profile
// and never touches OpenCode layout state or drafts.sqlite (R-0016).

// Short enough that three stacked backlog cards cannot fit under the header.
const SHORT_VIEWPORT_HEIGHT = 330

// Short enough that the whole board popup (header plus columns) cannot fit its fixed-height frame.
const TINY_VIEWPORT_HEIGHT = 240

async function openPanel(host: DesktopGuiHost, url: string): Promise<void> {
    await host.navigate(url)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

async function openBoardPopup(host: DesktopGuiHost, url: string, mode: "side" | "popup"): Promise<void> {
    await openPanel(host, url)
    await host.evaluate(`(() => { document.querySelector('[data-key="fleet-view-board"]').click(); return true })()`)
    await host.waitForKey("fleet-columns")
    if (mode === "side") {
        await host.clickKey("fleet-switch-view")
        await host.waitForKey("host-dialog-board")
        await host.waitForKey("fleet-card-T-0101")
        await host.waitForKey("fleet-columns")
    }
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
  const header = document.querySelector('[data-key="fleet-detail-header"]').getBoundingClientRect()
  const lines = Array.from(document.querySelectorAll('[data-key^="fleet-detail-line-"]'))
  const last = lines[lines.length - 1]
  const lastRect = last.getBoundingClientRect()
  return { lineCount: lines.length, lastKey: last.dataset.key, titleTop: header.top, lastBottom: lastRect.bottom, windowInnerHeight: window.innerHeight, scrollTop: body.scrollTop }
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

const LONG_TEXT_LINES = 120
const LONG_TEXT = Array.from({ length: LONG_TEXT_LINES }, (_, index) => `Text line ${index}`).join("\n")

/** Populated board whose long-text pages (context, rules, postmortems, sync status) are far taller than a dialog. */
function createLongTextPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if (method === "context") return { text: LONG_TEXT }
            if (method === "rules") return { count: 1, rules: [], markdown: LONG_TEXT }
            if (method === "postmortems") return { count: 1, items: [], markdown: LONG_TEXT }
            if (method !== "sync_status" || typeof result !== "object" || result === null) return result
            const mapping = Object.fromEntries(
                Array.from({ length: 600 }, (_, index) => [`field_${index}`, `value_${index}`]),
            )
            return { ...result, config: { ...(result as { config: object }).config, mapping } }
        },
    }
}

type TextPage = {
    name: string
    /** Select-option indexes that lead from the board to the page, in order. */
    path: number[]
    lastKey: string
}

// The pages the user reaches through Fleet actions. Each opens a long plain-text page.
const TEXT_PAGES: TextPage[] = [
    { name: "repository context", path: [0], lastKey: `fleet-text-line-${LONG_TEXT_LINES - 1}` },
    { name: "project rules", path: [5, 0], lastKey: `fleet-text-line-${LONG_TEXT_LINES - 1}` },
    { name: "postmortems", path: [6, 3, 0], lastKey: `fleet-text-line-${LONG_TEXT_LINES - 1}` },
    { name: "sync status", path: [7, 0], lastKey: "fleet-text-line-6" },
]

type PageProbe = {
    scrollTop: number
    scrollHeight: number
    clientHeight: number
    lastTop: number
    lastBottom: number
    bodyTop: number
    bodyBottom: number
    closeTop: number
    closeBottom: number
    windowInnerHeight: number
    nestedScrollers: number
}

/** Geometry of a page's one scroller, its last line, and its pinned close action. */
function pageProbe(bodyKey: string, lastKey: string, closeKey: string): string {
    return `(() => {
  const q = (key) => document.querySelector('[data-key="' + key + '"]')
  const body = q(${JSON.stringify(bodyKey)})
  const last = q(${JSON.stringify(lastKey)}).getBoundingClientRect()
  const close = q(${JSON.stringify(closeKey)}).getBoundingClientRect()
  const area = body.getBoundingClientRect()
  const nested = Array.from(body.querySelectorAll('*')).filter((el) => getComputedStyle(el).overflowY === 'auto' && el.scrollHeight > el.clientHeight + 1).length
  return { scrollTop: body.scrollTop, scrollHeight: body.scrollHeight, clientHeight: body.clientHeight, lastTop: last.top, lastBottom: last.bottom, bodyTop: area.top, bodyBottom: area.bottom, closeTop: close.top, closeBottom: close.bottom, windowInnerHeight: window.innerHeight, nestedScrollers: nested }
})()`
}

async function openTextPage(host: DesktopGuiHost, url: string, page: TextPage): Promise<void> {
    await openPanel(host, url)
    await host.clickKey("fleet-fleet-actions")
    for (const index of page.path) {
        await host.waitForKey(`host-select-option-${index}`)
        await host.clickKey(`host-select-option-${index}`)
    }
    await host.waitForKey("fleet-text-title")
    await host.waitForKey(page.lastKey)
}

describe(
    "OpenCode Desktop Fleet GUI presentation regressions",
    () => {
        let longColumnServer: PluginHostServer
        let longDetailServer: PluginHostServer
        let longTextServer: PluginHostServer
        let host: DesktopGuiHost
        let shortHost: DesktopGuiHost
        let tinyHost: DesktopGuiHost

        beforeAll(async () => {
            longColumnServer = await startPluginHostServer({ boardPort: createLongDoneColumnPort() })
            longDetailServer = await startPluginHostServer({ boardPort: createLongDetailPort() })
            longTextServer = await startPluginHostServer({ boardPort: createLongTextPort() })
            host = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs })
            tinyHost = await launchChromeGuiHost({ timeoutMs: timeouts.launchTimeoutMs, height: TINY_VIEWPORT_HEIGHT })
            shortHost = await launchChromeGuiHost({
                timeoutMs: timeouts.launchTimeoutMs,
                height: SHORT_VIEWPORT_HEIGHT,
            })
        }, timeouts.hookTimeoutMs)

        afterAll(async () => {
            if (host) await host.close()
            if (shortHost) await shortHost.close()
            if (tinyHost) await tinyHost.close()
            if (longColumnServer) await longColumnServer.close()
            if (longDetailServer) await longDetailServer.close()
            if (longTextServer) await longTextServer.close()
        })

        for (const mode of ["side", "popup"] as const) {
            it(`reaches the end of a long task detail by wheel in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(host, `${longDetailServer.url}/?mode=${mode}`)
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("fleet-detail-title")
                await host.waitForKey(`fleet-detail-line-description-${LONG_DETAIL_LINES - 1}`)
                const before = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                ensure(
                    before.lineCount === LONG_DETAIL_LINES,
                    `task detail must render every line: ${JSON.stringify(before)}`,
                )
                ensure(
                    before.lastBottom > before.windowInnerHeight,
                    `task detail must overflow the viewport: ${JSON.stringify(before)}`,
                )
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

            it(`scrolls a long task detail by PageDown in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(host, `${longDetailServer.url}/?mode=${mode}`)
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("fleet-detail-title")
                await host.waitForKey(`fleet-detail-line-description-${LONG_DETAIL_LINES - 1}`)
                await host.focusKey("fleet-detail-body")

                // Act
                await host.pressKeyboard("PageDown")

                // Assert
                await expect
                    .poll(async () => (await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)).scrollTop)
                    .toBeGreaterThan(0)
            })

            it(`reaches the end of a long task detail by End in the ${mode} layout`, async () => {
                // Arrange
                await openPanel(host, `${longDetailServer.url}/?mode=${mode}`)
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("fleet-detail-title")
                await host.waitForKey(`fleet-detail-line-description-${LONG_DETAIL_LINES - 1}`)
                const before = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                ensure(
                    before.lastBottom > before.windowInnerHeight,
                    `task detail must overflow the viewport: ${JSON.stringify(before)}`,
                )
                await host.focusKey("fleet-detail-body")

                // Act
                await host.pressKeyboard("End")

                // Assert
                await expect
                    .poll(async () => {
                        const probe = await host.evaluate<DetailReachProbe>(DETAIL_REACH_PROBE)
                        return probe.scrollTop > 0 && probe.lastBottom <= probe.windowInnerHeight
                    })
                    .toBe(true)
            })
        }

        for (const page of TEXT_PAGES) {
            for (const mode of ["side", "popup"] as const) {
                const probe = pageProbe("fleet-text-body", page.lastKey, "fleet-text-close")

                it(`reaches the end of the ${page.name} page by wheel in the ${mode} layout`, async () => {
                    // Arrange
                    await openTextPage(host, `${longTextServer.url}/?mode=${mode}`, page)
                    const before = await host.evaluate<PageProbe>(probe)
                    ensure(
                        before.scrollHeight > before.clientHeight,
                        `${page.name} text page must overflow the dialog: ${JSON.stringify(before)}`,
                    )
                    await keepFrame(host, `text-${page.name.replace(" ", "-")}-${mode}`, "opened")

                    // Act
                    for (let step = 0; step < 60; step += 1) await host.wheelKey("fleet-text-body", 600)
                    await keepFrame(host, `text-${page.name.replace(" ", "-")}-${mode}`, "scrolled")

                    // Assert
                    await expect
                        .poll(async () => (await host.evaluate<PageProbe>(probe)).lastBottom <= before.bodyBottom + 1)
                        .toBe(true)
                    const after = await host.evaluate<PageProbe>(probe)
                    expect(after.scrollTop).toBeGreaterThan(0)
                    expect(after.nestedScrollers).toBe(0)
                    expect(after.closeTop).toBeGreaterThanOrEqual(0)
                    expect(after.closeBottom).toBeLessThanOrEqual(after.windowInnerHeight)
                })

                it(`scrolls the ${page.name} page by PageDown in the ${mode} layout`, async () => {
                    // Arrange
                    await openTextPage(host, `${longTextServer.url}/?mode=${mode}`, page)
                    const before = await host.evaluate<PageProbe>(probe)
                    ensure(
                        before.scrollHeight > before.clientHeight,
                        `${page.name} text page must overflow the dialog: ${JSON.stringify(before)}`,
                    )
                    await host.focusKey("fleet-text-body")

                    // Act
                    await host.pressKeyboard("PageDown")

                    // Assert
                    await expect.poll(async () => (await host.evaluate<PageProbe>(probe)).scrollTop).toBeGreaterThan(0)
                })

                it(`reaches the end of the ${page.name} page by End in the ${mode} layout`, async () => {
                    // Arrange
                    await openTextPage(host, `${longTextServer.url}/?mode=${mode}`, page)
                    const before = await host.evaluate<PageProbe>(probe)
                    ensure(
                        before.scrollHeight > before.clientHeight,
                        `${page.name} text page must overflow the dialog: ${JSON.stringify(before)}`,
                    )
                    await host.focusKey("fleet-text-body")

                    // Act
                    await host.pressKeyboard("End")

                    // Assert
                    await expect
                        .poll(async () => {
                            const after = await host.evaluate<PageProbe>(probe)
                            return after.scrollTop > 0 && after.lastBottom <= after.bodyBottom + 1
                        })
                        .toBe(true)
                })
            }
        }

        it("keeps the close action visible and the text page scrollable in a short viewport", async () => {
            // Arrange
            const page = TEXT_PAGES[0]
            const probe = pageProbe("fleet-text-body", page.lastKey, "fleet-text-close")
            await openTextPage(shortHost, `${longTextServer.url}/?mode=popup`, page)

            // Act
            for (let step = 0; step < 60; step += 1) await shortHost.wheelKey("fleet-text-body", 600)

            // Assert
            await expect.poll(async () => (await shortHost.evaluate<PageProbe>(probe)).scrollTop).toBeGreaterThan(0)
            const after = await shortHost.evaluate<PageProbe>(probe)
            expect(after.closeTop).toBeGreaterThanOrEqual(0)
            expect(after.closeBottom).toBeLessThanOrEqual(after.windowInnerHeight)
            expect(after.lastBottom).toBeLessThanOrEqual(after.bodyBottom + 1)
        })

        it("restores the board popup after a text page closes", async () => {
            // Arrange
            const page = TEXT_PAGES[0]
            await openTextPage(host, `${longTextServer.url}/?mode=popup`, page)

            // Act
            await host.clickKey("fleet-text-close")

            // Assert
            await host.waitForKey("host-dialog-board")
            expect(await waitForGone(host, "host-dialog-text")).toBe(true)
        })

        const boardPopupProbe = `(() => {
  const panel = document.querySelector('[data-key="fleet-panel"]')
  const columns = document.querySelector('[data-key="fleet-columns"]')
  return {
    scrollTop: panel.scrollTop,
    scrollHeight: panel.scrollHeight,
    clientHeight: panel.clientHeight,
    columnsBottom: columns.getBoundingClientRect().bottom,
    panelBottom: panel.getBoundingClientRect().bottom,
  }
})()`

        for (const mode of ["side", "popup"] as const) {
            it(`scrolls the board popup by wheel in the ${mode} layout`, async () => {
                // Arrange
                await openBoardPopup(tinyHost, `${longColumnServer.url}/?mode=${mode}&dialogFrame=fixed`, mode)
                const before = await tinyHost.evaluate<{ scrollHeight: number; clientHeight: number }>(boardPopupProbe)
                ensure(
                    before.scrollHeight > before.clientHeight,
                    `board popup must overflow the dialog: ${JSON.stringify(before)}`,
                )
                await keepFrame(tinyHost, `board-popup-${mode}`, "opened")

                // Act
                await tinyHost.wheelKey("fleet-title", 400)
                await keepFrame(tinyHost, `board-popup-${mode}`, "scrolled")

                // Assert
                await expect
                    .poll(async () => (await tinyHost.evaluate<{ scrollTop: number }>(boardPopupProbe)).scrollTop)
                    .toBeGreaterThan(0)
                const after = await tinyHost.evaluate<{ columnsBottom: number; panelBottom: number }>(boardPopupProbe)
                expect(after.columnsBottom).toBeLessThanOrEqual(after.panelBottom + 1)
            })

            it(`scrolls the board popup by keyboard in the ${mode} layout`, async () => {
                // Arrange
                await openBoardPopup(tinyHost, `${longColumnServer.url}/?mode=${mode}&dialogFrame=fixed`, mode)
                await tinyHost.focusKey("fleet-panel")

                // Act
                await tinyHost.pressKeyboard("End")

                // Assert
                await expect
                    .poll(async () => (await tinyHost.evaluate<{ scrollTop: number }>(boardPopupProbe)).scrollTop)
                    .toBeGreaterThan(0)
                await expect
                    .poll(async () => {
                        const after = await tinyHost.evaluate<{ columnsBottom: number; panelBottom: number }>(
                            boardPopupProbe,
                        )
                        return after.columnsBottom <= after.panelBottom + 1
                    })
                    .toBe(true)
            })
        }
    },
    timeouts.testTimeoutMs,
)
