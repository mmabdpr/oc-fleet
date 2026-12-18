// True external-boundary visual integration tests: the Desktop GUI scenarios
// drive the actual packaged GUI modules in a real Chromium browser through the
// owned DesktopGuiHost adapter and real CDP screenshots, and the TUI scenarios
// launch the real OpenTUI host fixture through the real PTY. Deterministic
// board data comes from the owned board data port; the fixture uses an isolated
// temporary browser profile and never touches the user's OpenCode layout or
// drafts.sqlite. The seeded broken-frame assertions at the end are state-based
// unit tests over the TUI frame analyzer.

import { mkdir, readFile, writeFile } from "node:fs/promises"
import { dirname, join } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort } from "./harness/board-data.ts"
import { launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"
import { launchTuiHost, supportsRealTerminalHost } from "./harness/terminal-host.ts"
import {
    diffGuiBaseline,
    diffTuiBaseline,
    guiLayoutBaseline,
    type GuiLayoutBaseline,
} from "./harness/visual-baseline.ts"
import {
    analyzeGuiLayout,
    analyzeTuiLayout,
    GUI_GEOMETRY_EXPRESSION,
    LAYOUT_TOLERANCE_PX,
    normalizeTuiFrame,
    renderTerminalFrameSvg,
    type VisualGeometry,
    type VisualViolation,
} from "./harness/visual-layout.ts"

const harnessDir = dirname(fileURLToPath(import.meta.url))
const visualDir = join(harnessDir, "visual")
const baselinesDir = join(visualDir, "baselines")
const artifactsDir = join(visualDir, "artifacts")
const fixturesDir = join(visualDir, "fixtures")
const updateBaselines = process.env.VISUAL_UPDATE === "1" || process.env.npm_lifecycle_event === "test:visual:update"
const TEST_TIMEOUT_MS = 45000

type GuiCapture = {
    geometry: VisualGeometry
    screenshotBase64: string
}

async function writeFileEnsured(path: string, data: string | Uint8Array): Promise<void> {
    await mkdir(dirname(path), { recursive: true })
    await writeFile(path, data)
}

async function expectGuiBaseline(scenario: string, capture: GuiCapture): Promise<void> {
    const baseline = guiLayoutBaseline(scenario, capture.geometry)
    const screenshot = Buffer.from(capture.screenshotBase64, "base64")
    if (updateBaselines) {
        await writeFileEnsured(join(baselinesDir, "gui", `${scenario}.json`), `${JSON.stringify(baseline, null, 2)}\n`)
        await writeFileEnsured(join(baselinesDir, "screenshots", "gui", `${scenario}.png`), screenshot)
        return
    }
    const expectedText = await readFile(join(baselinesDir, "gui", `${scenario}.json`), "utf8")
    const expected = JSON.parse(expectedText) as GuiLayoutBaseline
    expect(diffGuiBaseline(expected, baseline, LAYOUT_TOLERANCE_PX)).toEqual([])
    await writeFileEnsured(
        join(artifactsDir, "gui", `${scenario}.json`),
        `${JSON.stringify(capture.geometry, null, 2)}\n`,
    )
    await writeFileEnsured(join(artifactsDir, "screenshots", "gui", `${scenario}.png`), screenshot)
}

async function expectTuiBaseline(scenario: string, frame: string, size: { cols: number; rows: number }): Promise<void> {
    const normalized = normalizeTuiFrame(frame)
    const svg = renderTerminalFrameSvg(frame, size)
    if (updateBaselines) {
        await writeFileEnsured(join(baselinesDir, "tui", `${scenario}.txt`), `${normalized}\n`)
        await writeFileEnsured(join(baselinesDir, "screenshots", "tui", `${scenario}.svg`), svg)
        return
    }
    const expected = await readFile(join(baselinesDir, "tui", `${scenario}.txt`), "utf8")
    expect(diffTuiBaseline(expected, normalized)).toEqual([])
    await writeFileEnsured(join(artifactsDir, "tui", `${scenario}.txt`), `${normalized}\n`)
    await writeFileEnsured(join(artifactsDir, "screenshots", "tui", `${scenario}.svg`), svg)
}

async function captureGui(
    host: DesktopGuiHost,
    url: string,
    waitKeys: readonly string[],
    afterOpen?: (host: DesktopGuiHost) => Promise<void>,
): Promise<GuiCapture> {
    await host.navigate(url)
    await host.clickKey("host-command-open")
    for (const key of waitKeys) await host.waitForKey(key)
    if (afterOpen) await afterOpen(host)
    const geometry = await host.evaluate<VisualGeometry>(GUI_GEOMETRY_EXPRESSION)
    const screenshotBase64 = await host.screenshot()
    return { geometry, screenshotBase64 }
}

type TuiCaptureOptions = {
    cols: number
    rows: number
    state?: "populated" | "empty" | "loading" | "error" | "blocked"
    viewMode: "panel" | "popup"
    overlay?: boolean
}

async function captureTui(
    options: TuiCaptureOptions,
    waitFor: readonly string[],
    afterOpen?: (host: Awaited<ReturnType<typeof launchTuiHost>>) => Promise<void>,
): Promise<string> {
    const host = await launchTuiHost({
        cols: options.cols,
        rows: options.rows,
        state: options.state ?? "populated",
        timeoutMs: 15000,
    })
    try {
        await host.waitForText("Fleet board")
        for (const needle of waitFor) await host.waitForText(needle)
        if (afterOpen) await afterOpen(host)
        await host.sync()
        return host.text()
    } finally {
        await host.dispose()
    }
}

describe("Desktop Fleet GUI visual layout regression", () => {
    let populatedServer: PluginHostServer
    let emptyServer: PluginHostServer
    let blockedServer: PluginHostServer
    let wideHost: DesktopGuiHost
    let narrowHost: DesktopGuiHost

    beforeAll(async () => {
        populatedServer = await startPluginHostServer()
        emptyServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "empty" }) })
        blockedServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "blocked" }) })
        wideHost = await launchChromeGuiHost()
        narrowHost = await launchChromeGuiHost({ width: 600, height: 1600 })
    }, TEST_TIMEOUT_MS)

    afterAll(async () => {
        if (wideHost) await wideHost.close()
        if (narrowHost) await narrowHost.close()
        if (populatedServer) await populatedServer.close()
        if (emptyServer) await emptyServer.close()
        if (blockedServer) await blockedServer.close()
    })

    it(
        "captures the populated side panel at 623px without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-side-populated", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the empty board state without layout violations",
        async () => {
            // Arrange
            const url = `${emptyServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-empty-backlog"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-side-empty", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the loading board state without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&state=loading`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-loading-text"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-side-loading", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the error board state without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&state=error`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-error-text"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-side-error", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the blocked board state without layout violations",
        async () => {
            // Arrange
            const url = `${blockedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, [
                "fleet-title",
                "fleet-card-T-0301",
                "fleet-card-blocked-T-0301",
            ])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-side-blocked", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the open sort dialog without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await host.clickKey("fleet-sort-backlog")
                await host.waitForKey("host-select-dialog")
            })

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-sort-dialog", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the narrow 360px side panel without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&width=360`

            // Act
            const capture = await captureGui(narrowHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-narrow-side", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the 360px mobile placement without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&width=360&placement=mobile`

            // Act
            const capture = await captureGui(narrowHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-mobile", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the wide popup dialog without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=popup&width=623`

            // Act
            const capture = await captureGui(wideHost, url, ["host-dialog-board", "fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-popup", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the narrow Inbox popup without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=inbox&width=360`

            // Act
            const capture = await captureGui(narrowHost, url, ["host-dialog-board", "fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            await expectGuiBaseline("gui-inbox-popup", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "detects the seeded broken GUI layout regression fixture",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&layout=broken`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])
            const violations = analyzeGuiLayout(capture.geometry)

            // Assert
            expect(violations).toContainEqual(expect.objectContaining({ rule: "horizontal-overflow" }))
            expect(violations).toContainEqual(expect.objectContaining({ rule: "card-spill" }))
            expect(violations.length).toBeGreaterThan(0)
        },
        TEST_TIMEOUT_MS,
    )
})

describe.skipIf(!supportsRealTerminalHost(process.platform))("Terminal Fleet TUI visual layout regression", () => {
    it(
        "captures the populated 150x45 panel without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["T-0102"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-panel-populated", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the narrow 80x50 panel without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 80, rows: 50, viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["T-0102"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-panel-narrow", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the popup view without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, viewMode: "popup" }

            // Act
            const frame = await captureTui(options, ["T-0102"], async (host) => {
                host.write("v")
                await host.waitForText("[ view: popup ]")
                await host.waitForText("WIP")
            })

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-popup", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the empty board state without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "empty", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["Backlog"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-empty", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the loading board state without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "loading", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["loading…"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-loading", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the error board state without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "error", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["[ retry ]"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-error", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the blocked board state without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "blocked", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["Waiting on review approval"])

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-blocked", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the open sort dialog without row overflow",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, viewMode: "panel", overlay: true }

            // Act
            const frame = await captureTui(options, ["T-0102"], async (host) => {
                await host.sync()
                const sortLabel = host.findText("Changed", 0)
                if (!sortLabel) throw new Error(`missing Changed header.\n${host.text()}`)
                host.press(sortLabel)
                await host.sync()
                host.release(sortLabel)
                await host.sync()
                await host.waitForText("Sort backlog")
            })

            // Assert
            expect(analyzeTuiLayout(frame, options)).toEqual([])
            await expectTuiBaseline("tui-sort-dialog", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it("detects the seeded broken TUI layout regression fixtures", async () => {
        // Arrange
        const panel = await readFile(join(fixturesDir, "broken-tui-panel.txt"), "utf8")
        const popup = await readFile(join(fixturesDir, "broken-tui-popup.txt"), "utf8")

        // Act
        const panelViolations: VisualViolation[] = analyzeTuiLayout(panel, {
            cols: 60,
            rows: 16,
            viewMode: "panel",
        })
        const popupViolations: VisualViolation[] = analyzeTuiLayout(popup, {
            cols: 70,
            rows: 10,
            viewMode: "popup",
        })

        // Assert
        expect(panelViolations).toContainEqual(expect.objectContaining({ rule: "clipped-column" }))
        expect(panelViolations).toContainEqual(expect.objectContaining({ rule: "card-spill" }))
        expect(popupViolations).toContainEqual(expect.objectContaining({ rule: "border-overlap" }))
        expect(popupViolations).toContainEqual(expect.objectContaining({ rule: "popup-overflow" }))
    })
})
