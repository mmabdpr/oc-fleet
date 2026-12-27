// True external-boundary visual integration tests: the Desktop GUI scenarios
// drive the actual packaged GUI modules in a real Chromium browser through the
// owned DesktopGuiHost adapter and real CDP screenshots, and the TUI scenarios
// launch the real OpenTUI host fixture through the real PTY. Deterministic
// board data comes from the owned board data port; the fixture uses an isolated
// temporary browser profile and never touches the user's OpenCode layout or
// drafts.sqlite. The seeded broken-frame assertions at the end are state-based
// unit tests over the TUI frame analyzer.

import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import { fileURLToPath } from "node:url"
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { createBoardDataPort, type WorkflowBoardSnapshot } from "./harness/board-data.ts"
import { launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { diffDesignTokens, GUI_DESIGN_TOKEN_EXPRESSION, type DesignTokenBaseline } from "./harness/design-tokens.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"
import { launchTuiHost, supportsRealTerminalHost, type TuiHostScenario } from "./harness/terminal-host.ts"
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
    type TuiLayoutOptions,
    type VisualGeometry,
} from "./harness/visual-layout.ts"
import {
    collectBaselineEntries,
    createReviewManifest,
    diffReviewManifest,
    normalizeBaselineReviewNote,
    type BaselineReviewManifest,
} from "./harness/visual-review.ts"

const harnessDir = dirname(fileURLToPath(import.meta.url))
const visualDir = join(harnessDir, "visual")
const baselinesDir = join(visualDir, "baselines")
const designTokensBaselinePath = join(baselinesDir, "gui", "design-tokens.json")
const artifactsDir = join(visualDir, "artifacts")
const fixturesDir = join(visualDir, "fixtures")
const updateBaselines = process.env.VISUAL_UPDATE === "1"
const reviewNote = updateBaselines ? normalizeBaselineReviewNote(process.env.VISUAL_REVIEW_NOTE) : ""
// Explicit budgets keep real-browser setup deterministic under CI load: each
// browser launch has a fixed budget inside the hook budget, and every test has
// its own fixed budget instead of relying on Vitest's implicit timeout.
const BROWSER_LAUNCH_TIMEOUT_MS = 30000
const HOOK_TIMEOUT_MS = 90000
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
    // Write reviewable artifacts before asserting so a failing capture can be inspected.
    await writeFileEnsured(
        join(artifactsDir, "gui", `${scenario}.json`),
        `${JSON.stringify(capture.geometry, null, 2)}\n`,
    )
    await writeFileEnsured(join(artifactsDir, "screenshots", "gui", `${scenario}.png`), screenshot)
    expect(analyzeGuiLayout(capture.geometry)).toEqual([])
    if (updateBaselines) {
        await writeFileEnsured(join(baselinesDir, "gui", `${scenario}.json`), `${JSON.stringify(baseline, null, 2)}\n`)
        await writeFileEnsured(join(baselinesDir, "screenshots", "gui", `${scenario}.png`), screenshot)
        return
    }
    const expectedText = await readFile(join(baselinesDir, "gui", `${scenario}.json`), "utf8")
    const expected = JSON.parse(expectedText) as GuiLayoutBaseline
    expect(diffGuiBaseline(expected, baseline, LAYOUT_TOLERANCE_PX)).toEqual([])
}

async function expectTuiBaseline(scenario: string, frame: string, options: TuiCaptureOptions): Promise<void> {
    const normalized = normalizeTuiFrame(frame)
    const svg = renderTerminalFrameSvg(frame, options)
    // Write reviewable artifacts before asserting so a failing capture can be inspected.
    await writeFileEnsured(join(artifactsDir, "tui", `${scenario}.txt`), `${normalized}\n`)
    await writeFileEnsured(join(artifactsDir, "screenshots", "tui", `${scenario}.svg`), svg)
    expect(analyzeTuiLayout(frame, tuiAnalysisOptions(options))).toEqual([])
    if (updateBaselines) {
        await writeFileEnsured(join(baselinesDir, "tui", `${scenario}.txt`), `${normalized}\n`)
        await writeFileEnsured(join(baselinesDir, "screenshots", "tui", `${scenario}.svg`), svg)
        return
    }
    const expected = await readFile(join(baselinesDir, "tui", `${scenario}.txt`), "utf8")
    expect(diffTuiBaseline(expected, normalized)).toEqual([])
}

async function recordTuiArtifact(scenario: string, frame: string, options: TuiCaptureOptions): Promise<void> {
    const normalized = normalizeTuiFrame(frame)
    const svg = renderTerminalFrameSvg(frame, options)
    await writeFileEnsured(join(artifactsDir, "tui", `${scenario}.txt`), `${normalized}\n`)
    await writeFileEnsured(join(artifactsDir, "screenshots", "tui", `${scenario}.svg`), svg)
    expect(analyzeTuiLayout(frame, tuiAnalysisOptions(options))).toEqual([])
}

async function clickTuiText(host: Awaited<ReturnType<typeof launchTuiHost>>, needle: string): Promise<void> {
    await host.sync()
    const point = host.findText(needle)
    if (!point) throw new Error(`missing "${needle}" in the rendered TUI.\n${host.text()}`)
    host.press(point)
    await host.sync()
    host.release(point)
    await host.sync()
}

async function expectDesignTokens(tokens: DesignTokenBaseline): Promise<void> {
    const serialized = `${JSON.stringify(tokens, null, 2)}\n`
    await writeFileEnsured(join(artifactsDir, "gui", "design-tokens.json"), serialized)
    if (updateBaselines) {
        await writeFileEnsured(designTokensBaselinePath, serialized)
        return
    }
    const expectedText = await readFile(designTokensBaselinePath, "utf8")
    const expected = JSON.parse(expectedText) as DesignTokenBaseline
    expect(diffDesignTokens(expected, tokens)).toEqual([])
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

async function captureTokenGui(
    host: DesktopGuiHost,
    url: string,
): Promise<{ capture: GuiCapture; tokens: DesignTokenBaseline }> {
    await host.navigate(url)
    await host.clickKey("host-command-open")
    for (const key of ["fleet-title", "fleet-card-T-0401"]) await host.waitForKey(key)
    const geometry = await host.evaluate<VisualGeometry>(GUI_GEOMETRY_EXPRESSION)
    const tokens = await host.evaluate<DesignTokenBaseline>(GUI_DESIGN_TOKEN_EXPRESSION)
    const screenshotBase64 = await host.screenshot()
    return { capture: { geometry, screenshotBase64 }, tokens }
}

async function recordGuiEvidence(scenario: string, capture: GuiCapture): Promise<void> {
    await writeFileEnsured(
        join(artifactsDir, "gui", `${scenario}.json`),
        `${JSON.stringify(capture.geometry, null, 2)}\n`,
    )
    await writeFileEnsured(
        join(artifactsDir, "screenshots", "gui", `${scenario}.png`),
        Buffer.from(capture.screenshotBase64, "base64"),
    )
}

async function openProjectRules(host: DesktopGuiHost): Promise<void> {
    await host.clickKey("fleet-fleet-actions")
    await host.waitForKey("host-select-dialog")
    await waitForGuiText(host, "host-select-title", "Fleet actions")
    await host.clickKey("host-select-option-5")
    await waitForGuiText(host, "host-select-title", "Project rules")
}

async function waitForGuiText(host: DesktopGuiHost, key: string, expected: string): Promise<void> {
    const deadline = Date.now() + 5000
    let last = ""
    while (Date.now() < deadline) {
        last = (await host.exists(key)) ? await host.text(key) : ""
        if (last === expected) return
        await new Promise((resolve) => setTimeout(resolve, 50))
    }
    throw new Error(`browser text mismatch for ${key}: expected ${expected}, got ${last}`)
}

async function openGlossaryFromFleetActions(host: DesktopGuiHost, server: PluginHostServer): Promise<void> {
    await host.clickKey("fleet-fleet-actions")
    await host.waitForKey("host-select-dialog")
    await waitForGuiText(host, "host-select-option-9", "Open glossary")
    server.clearRpcCalls()
    await host.clickKey("host-select-option-9")
    await host.waitForKey("fleet-glossary-panel")
    await host.waitForKey("fleet-glossary-term-0")
    await waitForGuiText(host, "fleet-glossary-term-0-term", "agent")
}

function expectOnlyGlossaryRpc(server: PluginHostServer): void {
    expect(server.rpcCalls()).toEqual([{ method: "call", inner: "glossary", directory: "/workspace" }])
}

async function waitForGuiTextPrefix(host: DesktopGuiHost, key: string, prefix: string): Promise<void> {
    const deadline = Date.now() + 5000
    let last = ""
    while (Date.now() < deadline) {
        last = (await host.exists(key)) ? await host.text(key) : ""
        if (last.startsWith(prefix)) return
        await new Promise((resolve) => setTimeout(resolve, 50))
    }
    throw new Error(`browser text mismatch for ${key}: expected prefix ${prefix}, got ${last}`)
}

async function openGuiSettings(host: DesktopGuiHost): Promise<void> {
    await host.clickKey("fleet-fleet-actions")
    await host.waitForKey("host-select-dialog")
    await waitForGuiText(host, "host-select-title", "Fleet actions")
    await waitForGuiText(host, "host-select-option-8", "Settings")
    await host.clickKey("host-select-option-8")
    await waitForGuiTextPrefix(host, "host-select-title", "Fleet settings")
}

type TuiCaptureOptions = {
    cols: number
    rows: number
    state?: "populated" | "empty" | "loading" | "error" | "blocked" | "tag-overflow"
    viewMode: "panel" | "popup"
    overlay?: boolean
    action?: string
    scenario?: TuiHostScenario
    command?: string
    view?: "panel" | "popup"
}

function tuiAnalysisOptions(options: TuiCaptureOptions): TuiLayoutOptions {
    const state = options.state ?? "populated"
    return {
        cols: options.cols,
        rows: options.rows,
        viewMode: options.viewMode,
        overlay: options.overlay,
        expectCards: state === "populated" || state === "blocked" || state === "tag-overflow",
    }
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
        scenario: options.scenario,
        timeoutMs: 15000,
        action: options.action,
        command: options.command,
        view: options.view,
    })
    try {
        if (!options.command) await host.waitForText("Fleet board")
        for (const needle of waitFor) await host.waitForText(needle)
        if (afterOpen) await afterOpen(host)
        await host.sync()
        return host.text()
    } finally {
        await host.dispose()
    }
}

async function waitForTuiSnapshot(
    statePath: string,
    predicate: (snapshot: WorkflowBoardSnapshot) => boolean,
    timeoutMs = 15000,
): Promise<WorkflowBoardSnapshot> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        try {
            const snapshot = JSON.parse(await readFile(statePath, "utf8")) as WorkflowBoardSnapshot
            if (predicate(snapshot)) return snapshot
        } catch {
            // The fixture writes snapshots atomically; retry until the file is readable.
        }
        if (Date.now() >= deadline) throw new Error("timed out waiting for the TUI workflow snapshot")
        await new Promise((resolveDelay) => setTimeout(resolveDelay, 30))
    }
}

describe("Desktop Fleet GUI visual layout regression", () => {
    let populatedServer: PluginHostServer
    let emptyServer: PluginHostServer
    let blockedServer: PluginHostServer
    let tokenServer: PluginHostServer
    let longServer: PluginHostServer
    let wideHost: DesktopGuiHost
    let narrowHost: DesktopGuiHost

    beforeAll(async () => {
        populatedServer = await startPluginHostServer()
        emptyServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "empty" }) })
        blockedServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "blocked" }) })
        tokenServer = await startPluginHostServer({ boardPort: createBoardDataPort({ state: "tokens" }) })
        longServer = await startPluginHostServer({ boardPort: createBoardDataPort({ long: true }) })
        wideHost = await launchChromeGuiHost({ timeoutMs: BROWSER_LAUNCH_TIMEOUT_MS })
        narrowHost = await launchChromeGuiHost({ width: 600, height: 1600, timeoutMs: BROWSER_LAUNCH_TIMEOUT_MS })
    }, HOOK_TIMEOUT_MS)

    afterAll(async () => {
        if (wideHost) await wideHost.close()
        if (narrowHost) await narrowHost.close()
        if (populatedServer) await populatedServer.close()
        if (emptyServer) await emptyServer.close()
        if (blockedServer) await blockedServer.close()
        if (tokenServer) await tokenServer.close()
        if (longServer) await longServer.close()
    }, HOOK_TIMEOUT_MS)

    it(
        "captures the populated side panel at 623px without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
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
            await expectGuiBaseline("gui-side-blocked", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the missing-board guidance state without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&state=missing`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-missing-title"])

            // Assert
            await expectGuiBaseline("gui-side-missing", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the reviewed card token fixture without layout violations",
        async () => {
            // Arrange
            const url = `${tokenServer.url}/?mode=side`

            // Act
            const { capture, tokens } = await captureTokenGui(wideHost, url)

            // Assert
            await expectGuiBaseline("gui-tokens", capture)
            await expectDesignTokens(tokens)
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
            await expectGuiBaseline("gui-narrow-side", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the 500px mobile placement with fixed-width horizontally scrollable columns",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&width=500&placement=mobile`

            // Act
            const capture = await captureGui(narrowHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(await narrowHost.attribute("host-panel", "data-placement")).toBe("mobile")
            expect(await narrowHost.attribute("host-panel", "data-width")).toBe("500")
            const backlogBox = await narrowHost.rect("fleet-column-backlog")
            const readyBox = await narrowHost.rect("fleet-column-ready")
            expect(backlogBox.width).toBeCloseTo(230, 0)
            expect(readyBox.width).toBeCloseTo(230, 0)
            expect(Math.abs(readyBox.y - backlogBox.y)).toBeLessThanOrEqual(1)
            expect(readyBox.x).toBeGreaterThan(backlogBox.x)
            const scroller = await narrowHost.evaluate<{ overflowX: string; scrollWidth: number; clientWidth: number }>(
                `(() => {
                    const row = document.querySelector('[data-key="fleet-columns"]')
                    return { overflowX: getComputedStyle(row).overflowX, scrollWidth: row.scrollWidth, clientWidth: row.clientWidth }
                })()`,
            )
            expect(scroller.overflowX).toBe("auto")
            expect(scroller.scrollWidth).toBeGreaterThan(scroller.clientWidth)
            await expectGuiBaseline("gui-mobile", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it.each([360, 500, 623])(
        "keeps the wrapped long-list toolbar and Restart loop control visible at %ipx without layout violations",
        async (width) => {
            // Arrange
            const host = width === 623 ? wideHost : narrowHost
            const url = `${longServer.url}/?mode=side&width=${width}`
            await host.navigate(url)
            await host.clickKey("host-command-open")
            for (const key of ["fleet-title", "fleet-restart-loop", "fleet-card-T-0501"]) await host.waitForKey(key)

            // Act
            const geometry = await host.evaluate<VisualGeometry>(GUI_GEOMETRY_EXPRESSION)

            // Assert
            expect(analyzeGuiLayout(geometry)).toEqual([])
            const actions = await host.rect("fleet-actions")
            const restart = await host.rect("fleet-restart-loop")
            const backlog = await host.rect("fleet-column-backlog")
            const ready = await host.rect("fleet-column-ready")
            const doneColumn = await host.evaluate<{ cards: number; overflowY: string }>(
                `(() => {
                    const column = document.querySelector('[data-key="fleet-column-done"]')
                    const list = document.querySelector('[data-key="fleet-column-cards-done"]')
                    return {
                        cards: column ? column.querySelectorAll('[data-key^="fleet-card-T-"]').length : 0,
                        overflowY: getComputedStyle(list).overflowY,
                    }
                })()`,
            )
            const panel = await host.evaluate<{ overflowY: string }>(
                `(() => {
                    const el = document.querySelector('[data-key="fleet-panel"]')
                    return { overflowY: getComputedStyle(el).overflowY }
                })()`,
            )
            expect(restart.width).toBeGreaterThan(0)
            expect(restart.height).toBeGreaterThan(0)
            if (width < 623) expect(actions.height).toBeGreaterThan(restart.height + 1)
            else expect(actions.height).toBeLessThanOrEqual(restart.height + 1)
            expect(restart.x).toBeGreaterThanOrEqual(actions.x)
            expect(restart.x + restart.width).toBeLessThanOrEqual(actions.x + actions.width + 1)
            expect(restart.y).toBeGreaterThanOrEqual(actions.y)
            expect(restart.y + restart.height).toBeLessThanOrEqual(actions.y + actions.height + 1)
            expect(Math.abs(ready.y - backlog.y)).toBeLessThanOrEqual(1)
            expect(ready.x).toBeGreaterThan(backlog.x)
            expect(doneColumn.cards).toBe(18)
            expect(doneColumn.overflowY).toBe("auto")
            expect(panel.overflowY).toBe("auto")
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
            await expectGuiBaseline("gui-inbox-popup", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the read-only glossary panel in the side layout through the glossary query only",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await openGlossaryFromFleetActions(host, populatedServer)
            })

            // Assert
            expect(await wideHost.exists("fleet-glossary-panel")).toBe(true)
            expect(await wideHost.exists("fleet-columns")).toBe(false)
            expect(await wideHost.text("fleet-glossary-term-3-term")).toBe("workspace")
            expect(await wideHost.text("fleet-glossary-term-3-avoid")).toBe(
                "avoid: project folder, shared root directory",
            )
            expect(await wideHost.exists("fleet-glossary-term-4")).toBe(false)
            expectOnlyGlossaryRpc(populatedServer)
            await expectGuiBaseline("gui-glossary-side", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the settings menu in the side layout without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], openGuiSettings)

            // Assert
            expect(await wideHost.text("host-select-title")).toContain("Fleet settings")
            expect(await wideHost.text("host-select-option-2")).toBe("architect: p/b-model · effort high · override")
            expect(await wideHost.text("host-select-option-10")).toBe("Model differs")
            await expectGuiBaseline("gui-settings-side", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the read-only glossary dialog in the popup layout through the glossary query only",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=popup&width=623`

            // Act
            const capture = await captureGui(
                wideHost,
                url,
                ["host-dialog-board", "fleet-title", "fleet-card-T-0101"],
                async (host) => {
                    await openGlossaryFromFleetActions(host, populatedServer)
                },
            )

            // Assert
            expect(await wideHost.exists("host-dialog-board")).toBe(true)
            expect(await wideHost.exists("fleet-glossary-panel")).toBe(true)
            expect(await wideHost.exists("fleet-columns")).toBe(false)
            expect(await wideHost.text("fleet-glossary-term-0-term")).toBe("agent")
            expectOnlyGlossaryRpc(populatedServer)
            await expectGuiBaseline("gui-glossary-popup", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the settings menu in the popup layout without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=popup&width=623`

            // Act
            const capture = await captureGui(
                wideHost,
                url,
                ["host-dialog-board", "fleet-title", "fleet-card-T-0101"],
                openGuiSettings,
            )

            // Assert
            expect(await wideHost.text("host-select-title")).toContain("Fleet settings")
            expect(await wideHost.text("host-select-option-7")).toBe("primary: p/b-model · effort medium")
            await expectGuiBaseline("gui-settings-popup", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the read-only glossary dialog in the narrow Inbox layout through the glossary query only",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=inbox&width=360`

            // Act
            const capture = await captureGui(
                narrowHost,
                url,
                ["host-dialog-board", "fleet-title", "fleet-card-T-0101"],
                async (host) => {
                    await openGlossaryFromFleetActions(host, populatedServer)
                },
            )

            // Assert
            expect(await narrowHost.exists("host-dialog-board")).toBe(true)
            expect(await narrowHost.exists("fleet-glossary-panel")).toBe(true)
            expect(await narrowHost.exists("fleet-columns")).toBe(false)
            expect(await narrowHost.text("fleet-glossary-term-3-avoid")).toBe(
                "avoid: project folder, shared root directory",
            )
            expectOnlyGlossaryRpc(populatedServer)
            await expectGuiBaseline("gui-glossary-inbox", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the settings menu in the Inbox layout without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=inbox&width=360`

            // Act
            const capture = await captureGui(
                narrowHost,
                url,
                ["host-dialog-board", "fleet-title", "fleet-card-T-0101"],
                openGuiSettings,
            )

            // Assert
            expect(await narrowHost.text("host-select-title")).toContain("Fleet settings")
            expect(await narrowHost.text("host-select-option-10")).toBe("Model differs")
            await expectGuiBaseline("gui-settings-inbox", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the side panel with a task detail overlay without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("host-dialog-task")
                await host.waitForKey("fleet-detail-title")
                await waitForGuiText(host, "fleet-detail-title", "Backlog alpha")
            })

            // Assert
            expect(await wideHost.text("fleet-detail-title")).toBe("Backlog alpha")
            expect(await wideHost.exists("fleet-columns")).toBe(true)
            expect(await wideHost.exists("host-dialog-task-frame")).toBe(true)
            await expectGuiBaseline("gui-side-task-detail", capture)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Inbox popup with a task detail overlay without layout violations",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=inbox&width=360`

            // Act
            const capture = await captureGui(
                narrowHost,
                url,
                ["host-dialog-board", "fleet-card-T-0101"],
                async (host) => {
                    await host.clickKey("fleet-card-T-0101")
                    await host.waitForKey("host-dialog-task")
                    await host.waitForKey("fleet-detail-title")
                    await waitForGuiText(host, "fleet-detail-title", "Backlog alpha")
                },
            )

            // Assert
            expect(await narrowHost.exists("host-dialog-board")).toBe(false)
            expect(await narrowHost.exists("fleet-columns")).toBe(false)
            expect(await narrowHost.exists("host-dialog-task")).toBe(true)
            await expectGuiBaseline("gui-inbox-task-detail", capture)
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
            expect(violations).toEqual(
                expect.arrayContaining([
                    expect.objectContaining({ rule: "horizontal-overflow" }),
                    expect.objectContaining({ rule: "card-spill" }),
                ]),
            )
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "detects the seeded pre-fix wrapped and stacked column regression fixture",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&layout=stacked`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])
            const violations = analyzeGuiLayout(capture.geometry)

            // Assert
            expect(violations).toEqual(
                expect.arrayContaining([
                    expect.objectContaining({ rule: "column-layout", key: "fleet-columns" }),
                    expect.objectContaining({ rule: "column-wrap" }),
                ]),
            )
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "detects the seeded pre-fix inline task detail regression fixture",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&detail=inline`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await host.clickKey("fleet-card-T-0101")
                await host.waitForKey("fleet-detail-title")
                await waitForGuiText(host, "fleet-detail-title", "Backlog alpha")
            })
            const violations = analyzeGuiLayout(capture.geometry)

            // Assert
            expect(violations).toEqual(
                expect.arrayContaining([
                    expect.objectContaining({
                        rule: "task-detail-overlay",
                        key: "fleet-detail",
                        message: "task detail must render inside the host task dialog overlay",
                    }),
                ]),
            )
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "renders four distinct colors for the current risk probes",
        async () => {
            // Arrange
            const url = `${tokenServer.url}/?mode=side`

            // Act
            const { tokens } = await captureTokenGui(wideHost, url)

            // Assert
            const colors = [
                tokens["risk-standard"].color,
                tokens["risk-risky"].color,
                tokens["risk-trivial"].color,
                tokens["risk-unclassified"].color,
            ]
            expect(new Set(colors).size).toBe(4)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "detects the seeded pre-fix design token regression fixture",
        async () => {
            // Arrange
            const currentTokens = (await captureTokenGui(wideHost, `${tokenServer.url}/?mode=side`)).tokens
            const legacyUrl = `${tokenServer.url}/?mode=side&design=legacy`

            // Act
            const { tokens: legacyTokens } = await captureTokenGui(wideHost, legacyUrl)
            const differences = diffDesignTokens(currentTokens, legacyTokens)

            // Assert
            expect(differences).toEqual(
                expect.arrayContaining([
                    expect.stringContaining("size-badge.borderTopWidth"),
                    expect.stringContaining("size-badge.borderTopStyle"),
                    expect.stringContaining("size-s.fontSize"),
                    expect.stringContaining("risk-risky.color"),
                    expect.stringContaining("risk-standard.color"),
                    expect.stringContaining("risk-trivial.color"),
                    expect.stringContaining("risk-unclassified.color"),
                ]),
            )
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows canonical workspace context and orchestrator labels in Fleet actions",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await host.clickKey("fleet-fleet-actions")
                await host.waitForKey("host-select-dialog")
            })
            await recordGuiEvidence("gui-actions-menu", capture)

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            expect(await wideHost.text("host-select-title")).toBe("Fleet actions")
            expect(await wideHost.text("host-select-option-0")).toBe("Workspace context")
            expect(await wideHost.text("host-select-option-1")).toBe("Open loop")
            expect(await wideHost.text("host-select-option-2")).toBe("Orchestrator")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "reports no orchestrator session from Fleet actions",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`
            await wideHost.navigate(url)
            await wideHost.clickKey("host-command-open")
            await wideHost.waitForKey("fleet-title")
            await wideHost.waitForKey("fleet-card-T-0101")

            // Act
            await wideHost.clickKey("fleet-fleet-actions")
            await wideHost.waitForKey("host-select-dialog")
            await waitForGuiText(wideHost, "host-select-title", "Fleet actions")
            await wideHost.clickKey("host-select-option-2")
            await wideHost.waitForKey("host-toast")

            // Assert
            expect(await wideHost.text("host-toast")).toContain("No orchestrator session.")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows the periodic rules review entry in the rules menu",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&prompt=Demo`

            // Act
            const rulesCapture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], openProjectRules)

            // Assert
            await recordGuiEvidence("gui-rules-menu", rulesCapture)
            expect(analyzeGuiLayout(rulesCapture.geometry)).toEqual([])
            expect(await wideHost.text("host-select-title")).toBe("Project rules")
            expect(await wideHost.text("host-select-option-4")).toBe("Periodic rules review status / create")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "offers canonical rule kinds without a forbidden option in the rule kind dialog",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&prompt=Demo`

            // Act
            const kindCapture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await openProjectRules(host)
                await host.clickKey("host-select-option-1")
                await waitForGuiText(host, "host-select-title", "Rule kind")
            })

            // Assert
            await recordGuiEvidence("gui-rule-kind-menu", kindCapture)
            expect(analyzeGuiLayout(kindCapture.geometry)).toEqual([])
            expect(await wideHost.text("host-select-title")).toBe("Rule kind")
            expect(await wideHost.text("host-select-option-0")).toBe("Requirement")
            expect(await wideHost.text("host-select-option-1")).toBe("Policy")
            expect(await wideHost.text("host-select-option-2")).toBe("Convention")
            expect(await wideHost.text("host-select-option-3")).toBe("Prevention")
            expect(await wideHost.exists("host-select-option-4")).toBe(false)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows the workspace context dialog from Fleet actions",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"], async (host) => {
                await host.clickKey("fleet-fleet-actions")
                await host.waitForKey("host-select-dialog")
                await waitForGuiText(host, "host-select-title", "Fleet actions")
                await host.clickKey("host-select-option-0")
                await host.waitForKey("host-alert-dialog")
            })
            await recordGuiEvidence("gui-context-dialog", capture)

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            expect(await wideHost.text("host-alert-title")).toBe("Workspace context")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps the default loop reply idle and hides orchestrator actions",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            expect(await wideHost.exists("fleet-open-loop")).toBe(false)
            expect(await wideHost.exists("fleet-open-orchestrator")).toBe(false)
            expect(await wideHost.text("fleet-tick-line")).toBe("needs tick: no")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps loop and orchestrator actions out of the toolbar for a loop parent outside the current session",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&loop=orchestrator-open`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])
            await recordGuiEvidence("gui-orchestrator-open", capture)

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            expect(await wideHost.exists("fleet-open-loop")).toBe(false)
            expect(await wideHost.exists("fleet-open-orchestrator")).toBe(false)
            expect(await wideHost.text("fleet-tick-line")).toContain("loop running")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps loop and orchestrator actions out of the toolbar inside the Fleet loop",
        async () => {
            // Arrange
            const url = `${populatedServer.url}/?mode=side&loop=orchestrator-return`

            // Act
            const capture = await captureGui(wideHost, url, ["fleet-title", "fleet-card-T-0101"])
            await recordGuiEvidence("gui-orchestrator-return", capture)

            // Assert
            expect(analyzeGuiLayout(capture.geometry)).toEqual([])
            expect(await wideHost.exists("fleet-open-loop")).toBe(false)
            expect(await wideHost.exists("fleet-open-orchestrator")).toBe(false)
            expect(await wideHost.text("fleet-tick-line")).toContain("loop running")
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
            await expectTuiBaseline("tui-popup", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Inbox home-route popup with the restart action without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "popup",
                action: "inbox",
            }

            // Act
            const frame = await captureTui(options, ["T-0102", "[ view: popup ]", "[ host route: home ]"])

            // Assert
            expect(frame).toContain("[ restart loop ]")
            await expectTuiBaseline("tui-inbox", frame, options)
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
            await expectTuiBaseline("tui-blocked", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the settings menu in the panel layout without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "panel",
                overlay: true,
                command: "settings",
            }

            // Act
            const frame = await captureTui(options, ["Fleet settings", "Model differs", "· override"])

            // Assert
            expect(frame).toContain("architect: p/b-model · effort high · override")
            expect(frame).toContain("Model differs")
            expect(frame).not.toContain("[ host route: home ]")
            await expectTuiBaseline("tui-settings-panel", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the settings menu in the popup layout without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "popup",
                overlay: true,
                command: "settings",
                view: "popup",
            }

            // Act
            const frame = await captureTui(options, [
                "Fleet settings",
                "Model differs",
                "Restart Fleet loop",
                "· override",
            ])

            // Assert
            expect(frame).toContain("architect: p/b-model · effort high · override")
            expect(frame).toContain("Model differs")
            expect(frame).not.toContain("[ host route: home ]")
            await expectTuiBaseline("tui-settings-popup", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Inbox home-route settings menu as VM text and SVG artifacts without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "popup",
                overlay: true,
                action: "inbox",
                command: "settings",
            }

            // Act
            const frame = await captureTui(options, [
                "[ host route: home ]",
                "[ host panel: fullscreen ]",
                "Fleet settings",
                "Model differs",
                "Restart Fleet loop",
                "· override",
            ])

            // Assert
            expect(frame).toContain("[ host route: home ]")
            expect(frame).toContain("fleet: p/a-model")
            expect(frame).toContain("architect: p/b-model · effort high · override")
            expect(frame).toContain("primary: p/b-model · effort medium")
            expect(frame).not.toContain("Default")
            await recordTuiArtifact("tui-settings-inbox", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Inbox home-route effort picker as VM text and SVG artifacts without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "popup",
                overlay: true,
                action: "inbox",
                command: "settings",
            }

            // Act
            const frame = await captureTui(options, ["[ host route: home ]", "Fleet settings"], async (host) => {
                await clickTuiText(host, "primary: p/b-model · effort medium")
                await host.waitForText("Change")
                await clickTuiText(host, "Effort")
                await host.waitForText("Effort for primary")
            })

            // Assert
            expect(frame).toContain("[ host route: home ]")
            expect(frame).toContain("Effort for primary")
            expect(frame).toContain("low")
            expect(frame).toContain("medium")
            expect(frame).toContain("high")
            expect(frame).not.toContain("Default")
            await recordTuiArtifact("tui-settings-inbox-effort", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Inbox home-route model picker as VM text and SVG artifacts without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "popup",
                overlay: true,
                action: "inbox",
                command: "settings",
            }

            // Act
            const frame = await captureTui(options, ["[ host route: home ]", "Fleet settings"], async (host) => {
                await clickTuiText(host, "primary: p/b-model · effort medium")
                await host.waitForText("Change")
                await clickTuiText(host, "Model")
                await host.waitForText("Model for primary")
            })

            // Assert
            expect(frame).toContain("[ host route: home ]")
            expect(frame).toContain("Model for primary")
            expect(frame).toContain("p/a-model")
            expect(frame).toContain("p/b-model")
            expect(frame).toContain("p/c-model")
            expect(frame).toContain("Other model…")
            expect(frame).not.toContain("Default")
            await recordTuiArtifact("tui-settings-inbox-model", frame, options)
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
                const sortLabel = host.findText("Last changed", 0)
                if (!sortLabel) throw new Error(`missing Last changed header.\n${host.text()}`)
                host.press(sortLabel)
                await host.sync()
                host.release(sortLabel)
                await host.sync()
                await host.waitForText("Sort Backlog")
            })

            // Assert
            await expectTuiBaseline("tui-sort-dialog", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures tag chips and the +N overflow on a board with overflowing tags",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "tag-overflow", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["T-0102", "#ui #core #docs #release"])

            // Assert
            expect(frame).toMatch(/#ui #core #docs #release \+\d/)
            await expectTuiBaseline("tui-tags", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the board-wide tag filter on a board with overflowing tags",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "tag-overflow", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["T-0102"], async (host) => {
                host.write("g")
                await host.waitForText("Filter board by tags")
                host.write("docs\r")
                await host.waitForTextGone("Filter board by tags")
                await host.waitForTextGone("T-0102")
            })

            // Assert
            expect(frame).toContain("T-0203")
            expect(frame).not.toContain("T-0102")
            await expectTuiBaseline("tui-tags-board-filter", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the lane tag filter on a board with overflowing tags",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = { cols: 150, rows: 45, state: "tag-overflow", viewMode: "panel" }

            // Act
            const frame = await captureTui(options, ["T-0102"], async (host) => {
                host.write("f")
                await host.waitForText("lane by tags")
                host.write("core\r")
                await host.waitForTextGone("lane by tags")
                await host.waitForTextGone("T-0102")
            })

            // Assert
            expect(frame).toContain("T-0101")
            expect(frame).not.toContain("T-0102")
            await expectTuiBaseline("tui-tags-lane-filter", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the read-only project glossary through the TUI glossary action without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                state: "populated",
                viewMode: "panel",
                overlay: true,
                action: "glossary",
            }

            // Act
            const frame = await captureTui(options, ["Project glossary", "avoid: assistant"])

            // Assert
            expect(frame).toContain("Prompt file that implements a role.")
            expect(frame).toContain("avoid: project folder, shared root directory")
            expect(frame).not.toContain("legacy term")
            await expectTuiBaseline("tui-glossary", frame, options)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Open orchestrator action in the panel without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "panel",
                scenario: "orchestrator-open",
            }

            // Act
            const frame = await captureTui(options, ["Fleet loop", "Open"])

            // Assert
            await expectTuiBaseline("tui-orchestrator-open", frame, options)
            expect(frame).toContain("Open orchestrator")
            expect(frame).not.toContain("Open coordinator")
            expect(frame).not.toContain("c coordinator")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the Return to orchestrator action inside the Fleet loop without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "panel",
                scenario: "orchestrator-return",
            }

            // Act
            const frame = await captureTui(options, ["Fleet loop", "Return"])

            // Assert
            await expectTuiBaseline("tui-orchestrator-return", frame, options)
            expect(frame).toContain("Return to orchestrator")
            expect(frame).not.toContain("Return to coordinator")
            expect(frame).not.toContain("c coordinator")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "captures the TUI help dialog with workspace context and orchestrator shortcuts without layout violations",
        async () => {
            // Arrange
            const options: TuiCaptureOptions = {
                cols: 150,
                rows: 45,
                viewMode: "panel",
                overlay: true,
            }

            // Act
            const frame = await captureTui(options, ["T-0102"], async (host) => {
                host.write("?")
                await host.waitForText("Fleet: TUI help")
            })

            // Assert
            await expectTuiBaseline("tui-help", frame, options)
            expect(frame).toContain("workspace context")
            expect(frame).toContain("c orchestrator")
            expect(frame).not.toContain("c coordinator")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "restarts the Fleet loop through the real terminal fixture",
        async () => {
            // Arrange
            const dir = await mkdtemp(join(tmpdir(), "fleet-tui-restart-"))
            const statePath = join(dir, "state.json")
            const host = await launchTuiHost({ cols: 150, rows: 45, statePath, timeoutMs: 15000 })
            try {
                await host.waitForText("Fleet board")
                await host.waitForText("[ restart loop ]")
                await waitForTuiSnapshot(statePath, (snapshot) => snapshot.tasks.length === 6)
                await host.sync()
                const restart = host.findText("[ restart loop ]")
                if (!restart) throw new Error(`missing restart control.\n${host.text()}`)

                // Act
                host.press(restart)
                await host.sync()
                host.release(restart)
                await host.sync()

                // Assert
                const snapshot = await waitForTuiSnapshot(
                    statePath,
                    (state) => state.loop.session === "ses_loop_restart",
                )
                expect(snapshot.loop).toEqual({
                    paused: false,
                    ticks: 0,
                    session: "ses_loop_restart",
                    running: true,
                })
                await host.waitForText("Fleet loop (running)")
            } finally {
                await host.dispose()
                await rm(dir, { recursive: true, force: true })
            }
        },
        TEST_TIMEOUT_MS,
    )
})

const brokenTuiFixtures: Array<{
    name: string
    fixture: string
    options: TuiLayoutOptions
    expectedRules: string[]
}> = [
    {
        name: "panel",
        fixture: "broken-tui-panel.txt",
        options: { cols: 60, rows: 16, viewMode: "panel", expectCards: true },
        expectedRules: ["clipped-column", "card-spill"],
    },
    {
        name: "popup",
        fixture: "broken-tui-popup.txt",
        options: { cols: 70, rows: 10, viewMode: "popup" },
        expectedRules: ["border-overlap", "popup-overflow"],
    },
]

describe("seeded broken TUI layout regression fixtures", () => {
    it.each(brokenTuiFixtures)(
        "detects the seeded broken $name layout",
        async ({ fixture, options, expectedRules }) => {
            // Arrange
            const frame = await readFile(join(fixturesDir, fixture), "utf8")

            // Act
            const violations = analyzeTuiLayout(frame, options)

            // Assert
            expect(violations).toEqual(
                expect.arrayContaining(expectedRules.map((rule) => expect.objectContaining({ rule }))),
            )
        },
    )
})

describe("reviewed visual baseline manifest", () => {
    it("seals updated baselines with the review note or verifies tracked hashes", async () => {
        // Arrange
        const entries = await collectBaselineEntries(baselinesDir)
        const manifestPath = join(baselinesDir, "review.json")
        if (updateBaselines) {
            const manifest = createReviewManifest(entries, reviewNote)

            // Act
            await writeFileEnsured(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`)

            // Assert
            const written = JSON.parse(await readFile(manifestPath, "utf8")) as BaselineReviewManifest
            expect(written).toEqual(manifest)
            return
        }
        const expected = JSON.parse(await readFile(manifestPath, "utf8")) as BaselineReviewManifest

        // Act
        const differences = diffReviewManifest(expected, entries)

        // Assert
        expect(differences).toEqual([])
    })
})
