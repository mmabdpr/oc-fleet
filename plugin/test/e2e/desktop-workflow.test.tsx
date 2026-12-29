import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { mkdirSync, rmSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { launchChromeGuiHost, type DesktopGuiHost } from "./harness/chrome-host.ts"
import { createRichDetailPort, createWorkflowBoardPort, type WorkflowBoardSnapshot } from "./harness/board-data.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

// True external-boundary integration tests (R-0003): a real Chromium browser
// host drives the actual packaged Fleet GUI through CDP mouse clicks and text
// input, with deterministic isolated fixture state per test. The browser uses
// an isolated temporary profile and never touches user layouts or drafts.sqlite
// (R-0016).

const TEST_TIMEOUT_MS = 30000

type ScenarioArtifacts = {
    dir: string
    log(step: string, detail?: string): void
    write(name: string, data: string | Buffer): void
}

function artifactsRoot(): string {
    return (
        process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e")
    )
}

function createArtifacts(suite: string, scenario: string): ScenarioArtifacts {
    const dir = join(artifactsRoot(), suite, scenario)
    rmSync(dir, { recursive: true, force: true })
    mkdirSync(dir, { recursive: true })
    const lines: string[] = []
    return {
        dir,
        log(step, detail) {
            lines.push(detail === undefined ? step : `${step}: ${detail}`)
            mkdirSync(dir, { recursive: true })
            writeFileSync(join(dir, "workflow.log"), `${lines.join("\n")}\n`)
        },
        write(name, data) {
            mkdirSync(dir, { recursive: true })
            writeFileSync(join(dir, name), data)
        },
    }
}

function finishArtifacts(artifacts: ScenarioArtifacts, failed: boolean): void {
    if (!failed && process.env.OC_FLEET_E2E_KEEP_ARTIFACTS !== "1") {
        rmSync(artifacts.dir, { recursive: true, force: true })
    }
}

async function finishDesktopScenario(
    host: DesktopGuiHost,
    artifacts: ScenarioArtifacts,
    failed: boolean,
): Promise<void> {
    if (failed) {
        artifacts.log("failure", "workflow failed before completion")
        try {
            const image = await host.screenshot()
            artifacts.write("failure.png", Buffer.from(image, "base64"))
        } catch {
            // Keep the failure log even when the browser page cannot be captured.
        }
    }
    finishArtifacts(artifacts, failed)
}

function delay(ms: number): Promise<void> {
    return new Promise((resolveDelay) => setTimeout(resolveDelay, ms))
}

async function waitUntil<T>(probe: () => Promise<T>, predicate: (value: T) => boolean, timeoutMs = 5000): Promise<T> {
    const deadline = Date.now() + timeoutMs
    let last = await probe()
    while (!predicate(last) && Date.now() < deadline) {
        await delay(50)
        last = await probe()
    }
    if (!predicate(last)) throw new Error(`workflow condition not met; last value: ${JSON.stringify(last)}`)
    return last
}

async function waitForCards(host: DesktopGuiHost, columnId: string, expected: string[]): Promise<string[]> {
    return waitUntil(
        () => host.cardOrder(columnId),
        (order) => JSON.stringify(order) === JSON.stringify(expected),
    )
}

async function openBoard(host: DesktopGuiHost, server: PluginHostServer): Promise<void> {
    await host.navigate(`${server.url}/`)
    await host.waitForKey("host-command-open")
    await host.clickKey("host-command-open")
    await host.waitForKey("fleet-title")
    await host.waitForKey("fleet-card-T-0101")
}

async function captureStage(
    host: DesktopGuiHost,
    artifacts: ScenarioArtifacts,
    name: string,
    detail: string,
): Promise<void> {
    const image = await host.screenshot()
    artifacts.write(`${name}.png`, Buffer.from(image, "base64"))
    artifacts.log(name, detail)
}

async function applyFilter(host: DesktopGuiHost, query: string): Promise<void> {
    await host.clickKey("fleet-search")
    await host.waitForKey("host-prompt-dialog")
    await waitUntil(
        () => host.text("host-prompt-title"),
        (title) => title === "Filter tasks",
    )
    await host.clickKey("host-prompt-input")
    await host.typeText(query)
    await host.clickKey("host-prompt-confirm")
    await waitForCards(host, "backlog", ["T-0102"])
}

type DetailGeometry = {
    scrollTop: number
    bodyBottom: number
    descriptionBottom: number
    lastAttachmentBottom: number
    actionsAboveTitle: boolean
    headerTop: number
}

const DETAIL_GEOMETRY = `(() => {
  const rect = (key) => document.querySelector('[data-key="' + key + '"]').getBoundingClientRect()
  const body = document.querySelector('[data-key="fleet-detail-body"]')
  const title = rect("fleet-detail-title")
  const actions = ["fleet-detail-back", "fleet-detail-prev", "fleet-detail-next", "fleet-detail-refresh", "fleet-detail-actions", "fleet-detail-close"].map(rect)
  const attachment = document.querySelector('[data-key="fleet-attachment-A-0102-2"]')
  const description = document.querySelector('[data-key="fleet-detail-line-description-0"]')
  return {
    scrollTop: body.scrollTop,
    bodyBottom: body.getBoundingClientRect().bottom,
    descriptionBottom: description ? description.getBoundingClientRect().bottom : 0,
    lastAttachmentBottom: attachment ? attachment.getBoundingClientRect().bottom : 0,
    actionsAboveTitle: actions.every((action) => action.bottom <= title.top + 1),
    headerTop: rect("fleet-detail-header").top,
  }
})()`

describe("OpenCode Desktop Fleet GUI click-through workflows", () => {
    let host: DesktopGuiHost

    beforeAll(async () => {
        host = await launchChromeGuiHost()
    }, TEST_TIMEOUT_MS)

    afterAll(async () => {
        if (host) await host.close()
    })

    it(
        "opens the Fleet board panel from the command palette and renders the isolated fixture",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "open-panel")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await host.navigate(`${server.url}/`)
                await host.waitForKey("host-command-open")

                // Act
                await host.clickKey("host-command-open")

                // Assert
                await host.waitForKey("fleet-title")
                await host.waitForKey("fleet-card-T-0101")
                expect(await host.text("fleet-title")).toBe("Fleet board")
                expect(await host.exists("host-panel")).toBe(true)
                expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                    "T-0102",
                    "T-0103",
                    "T-0101",
                ])
                expect(await waitForCards(host, "ready", ["T-0202", "T-0203", "T-0201"])).toEqual([
                    "T-0202",
                    "T-0203",
                    "T-0201",
                ])
                await captureStage(host, artifacts, "board-open", "Fleet board opened in the side panel")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens a task detail card with visible metadata and acceptance criteria",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "inspect-task-detail")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-card-T-0102")

                // Assert
                await host.waitForKey("fleet-detail-title")
                expect(
                    await waitUntil(
                        () => host.text("fleet-detail-title"),
                        (value) => value === "Backlog beta",
                    ),
                ).toBe("Backlog beta")
                expect(await host.text("fleet-detail-status")).toBe("Backlog")
                expect(await host.text("fleet-detail-meta-label-0")).toBe("Priority")
                expect(await host.text("fleet-detail-meta-value-0")).toBe("P30")
                expect(await host.text("fleet-detail-line-acceptance-0")).toBe(
                    "Acceptance: verify isolated fixture workflow",
                )
                expect(await host.text("fleet-detail-line-description-0")).toBe("Workflow fixture task body")
                expect(await host.text("fleet-detail-meta-label-4")).toBe("Owner")
                expect(await host.text("fleet-detail-meta-value-4")).toBe("—")
                expect(boardPort.snapshot().tasks.find((task) => task.id === "T-0102")?.status).toBe("backlog")
                await captureStage(host, artifacts, "task-detail", "Task T-0102 detail opened from its card")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it.each([
        { layout: "sidebar", mode: "side" },
        { layout: "popup", mode: "popup" },
    ])(
        "shows the description, header actions, and every section of a rich task in the $layout layout",
        async ({ layout, mode }) => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", `rich-task-detail-${layout}`)
            const server = await startPluginHostServer({ boardPort: createRichDetailPort() })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=${mode}`)
                await host.waitForKey("host-command-open")
                await host.clickKey("host-command-open")
                await host.waitForKey("fleet-card-T-0102")

                // Act
                await host.clickKey("fleet-card-T-0102")
                await host.waitForKey("fleet-detail-line-description-0")
                await captureStage(host, artifacts, `task-detail-${layout}`, "Rich task detail as first opened")

                // Assert
                const onOpen = await host.evaluate<DetailGeometry>(DETAIL_GEOMETRY)
                expect(onOpen.scrollTop).toBe(0)
                expect(onOpen.descriptionBottom, "description is visible without scrolling").toBeLessThanOrEqual(
                    onOpen.bodyBottom,
                )
                expect(onOpen.actionsAboveTitle, "detail actions sit in the top bar above the title").toBe(true)
                expect(await host.text("fleet-detail-line-description-1")).toBe("Rich description second line")
                expect(await host.text("fleet-detail-touch-1")).toContain("plugin/gui/board-model.js")
                expect(await host.exists("fleet-detail-link-dependencies-1")).toBe(true)
                expect(await host.exists("fleet-detail-next-card")).toBe(true)
                await host.clickKey("fleet-detail-tab-reviews")
                expect(await host.text("fleet-detail-line-reviews-0")).toBe("APPROVE primary · Reads well")
                await host.clickKey("fleet-detail-tab-activity")
                expect(await host.text("fleet-detail-checkpoint-time-0")).toBe("2026-01-02 03:04:05")
                expect(await host.text("fleet-detail-checkpoint-time-2")).toBe("2026-01-02 05:06:07")
                await host.clickKey("fleet-detail-tab-files")
                expect(await host.text("fleet-attachment-name-A-0102-2")).toBe("notes.txt")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it.each([
        { layout: "sidebar", mode: "side" },
        { layout: "popup", mode: "popup" },
    ])(
        "scrolls a rich task detail to its last attachment in the $layout layout",
        async ({ layout, mode }) => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", `rich-task-detail-scroll-${layout}`)
            const server = await startPluginHostServer({ boardPort: createRichDetailPort() })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=${mode}`)
                await host.waitForKey("host-command-open")
                await host.clickKey("host-command-open")
                await host.waitForKey("fleet-card-T-0102")
                await host.clickKey("fleet-card-T-0102")
                await host.waitForKey("fleet-detail-title")
                await host.waitForKey("fleet-detail-line-description-0")
                await host.clickKey("fleet-detail-tab-files")
                await host.waitForKey("fleet-attachment-name-A-0102-2")

                // Act
                await host.wheelKey("fleet-detail-body", 100000)

                // Assert
                const scrolled = await waitUntil(
                    () => host.evaluate<DetailGeometry>(DETAIL_GEOMETRY),
                    (geometry) => geometry.lastAttachmentBottom <= geometry.bodyBottom + 1,
                )
                expect(scrolled.scrollTop).toBeGreaterThan(0)
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "filters tasks through the search prompt and shows only matching cards",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "filter-tasks")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await applyFilter(host, "beta")

                // Assert
                expect(await waitForCards(host, "backlog", ["T-0102"])).toEqual(["T-0102"])
                expect(await waitForCards(host, "ready", ["T-0202"])).toEqual(["T-0202"])
                expect(await host.exists("fleet-clear-filter")).toBe(true)
                expect(await host.exists("fleet-card-T-0101")).toBe(false)
                expect(boardPort.snapshot().tasks).toHaveLength(6)
                await captureStage(host, artifacts, "filtered", "Tasks filtered by the beta search prompt")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "clears the task filter with the clear-filter action and restores the board",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "clear-filter")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)
                await applyFilter(host, "beta")

                // Act
                await host.clickKey("fleet-clear-filter")

                // Assert
                expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                    "T-0102",
                    "T-0103",
                    "T-0101",
                ])
                expect(await waitForCards(host, "ready", ["T-0202", "T-0203", "T-0201"])).toEqual([
                    "T-0202",
                    "T-0203",
                    "T-0201",
                ])
                expect(
                    await waitUntil(
                        () => host.exists("fleet-clear-filter"),
                        (value) => value === false,
                    ),
                ).toBe(false)
                await captureStage(host, artifacts, "filter-cleared", "Filter cleared and full board restored")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "adds a task through the add-task prompt dialogs and updates the board and fixture state",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "add-task")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-add")
                await host.waitForKey("host-prompt-dialog")
                await waitUntil(
                    () => host.text("host-prompt-title"),
                    (title) => title === "Add task",
                )
                await host.clickKey("host-prompt-input")
                await host.typeText("Workflow added task")
                await host.clickKey("host-prompt-confirm")
                await host.waitForKey("host-prompt-dialog")
                await waitUntil(
                    () => host.text("host-prompt-title"),
                    (title) => title === "Acceptance criteria",
                )
                await host.clickKey("host-prompt-input")
                await host.typeText("Acceptance: added task is visible")
                await host.clickKey("host-prompt-confirm")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "T-0301 created.",
                    ),
                ).toBe("T-0301 created.")
                expect(
                    await waitUntil(
                        () => host.cardOrder("ready"),
                        (order) => order[0] === "T-0301" && order.length === 4,
                    ),
                ).toEqual(["T-0301", "T-0202", "T-0203", "T-0201"])
                expect(await host.text("fleet-card-title-T-0301")).toBe("Workflow added task")
                const snapshot = boardPort.snapshot()
                expect(snapshot.tasks.find((task) => task.id === "T-0301")).toMatchObject({
                    title: "Workflow added task",
                    status: "ready",
                    acceptance: "Acceptance: added task is visible",
                })
                expect(snapshot.status.counts).toMatchObject({ backlog: 3, ready: 4 })
                await captureStage(host, artifacts, "task-added", "New task T-0301 created and rendered")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "runs a forced tick from the toolbar and records the tick in the UI and fixture state",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "run-tick")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-run")

                // Assert
                await host.waitForKey("fleet-notice-message")
                expect(
                    await waitUntil(
                        () => host.text("fleet-notice-message"),
                        (value) => value.includes("tick started"),
                    ),
                ).toContain("tick started")
                const snapshot: WorkflowBoardSnapshot = boardPort.snapshot()
                expect(snapshot.controls).toMatchObject({ ticks: 1, tickCalls: 1 })
                expect(snapshot.loop).toEqual({ paused: false, ticks: 1 })
                expect(snapshot.loopState.ticks).toBe(1)
                await captureStage(host, artifacts, "tick-started", "Forced tick started from the toolbar")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows a default warning toast for an idle sidebar tick and reloads the board",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "idle-tick-sidebar")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({
                boardPort: {
                    ...boardPort,
                    tick: () => ({ started: false, reason: "a fleet tick is already running" }),
                },
            })
            let failed = true
            try {
                await openBoard(host, server)
                server.clearRpcCalls()

                // Act
                await host.clickKey("fleet-run")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "a fleet tick is already running",
                    ),
                ).toBe("a fleet tick is already running")
                expect(await host.attribute("host-toast", "data-variant")).toBe("default")
                expect(await host.attribute("host-toast", "data-icon")).toBe("warning")
                expect(
                    server.rpcCalls().some((call) => call.method === "tick" && call.directory === "/workspace"),
                ).toBe(true)
                expect(
                    await waitUntil(
                        async () =>
                            server
                                .rpcCalls()
                                .some(
                                    (call) =>
                                        call.method === "call" &&
                                        call.inner === "board_tasks" &&
                                        call.directory === "/workspace",
                                ),
                        Boolean,
                    ),
                ).toBe(true)
                await captureStage(host, artifacts, "idle-tick-sidebar", "Idle tick warned in the sidebar")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows a default warning toast for an idle popup tick and reloads the board",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "idle-tick-popup")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({
                boardPort: {
                    ...boardPort,
                    tick: () => ({ started: false, reason: "a fleet tick is already running" }),
                },
            })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=popup`)
                await host.waitForKey("host-command-open")
                await host.clickKey("host-command-open")
                await host.waitForKey("host-dialog-board")
                await host.waitForKey("fleet-card-T-0101")
                await host.waitForKey("fleet-run")
                server.clearRpcCalls()

                // Act
                await host.clickKey("fleet-run")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "a fleet tick is already running",
                    ),
                ).toBe("a fleet tick is already running")
                expect(await host.attribute("host-toast", "data-variant")).toBe("default")
                expect(await host.attribute("host-toast", "data-icon")).toBe("warning")
                expect(
                    server.rpcCalls().some((call) => call.method === "tick" && call.directory === "/workspace"),
                ).toBe(true)
                expect(
                    await waitUntil(
                        async () =>
                            server
                                .rpcCalls()
                                .some(
                                    (call) =>
                                        call.method === "call" &&
                                        call.inner === "board_tasks" &&
                                        call.directory === "/workspace",
                                ),
                        Boolean,
                    ),
                ).toBe(true)
                await captureStage(host, artifacts, "idle-tick-popup", "Idle tick warned in the popup")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "pauses the fleet from the toolbar and reflects the paused state in the UI and fixture state",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "pause-fleet")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-loop")
                await host.waitForKey("host-select-dialog")
                await host.waitForKey("host-select-option-1")
                await host.clickKey("host-select-option-1")

                // Assert
                await host.waitForKey("fleet-pause")
                expect(
                    await waitUntil(
                        () => host.text("fleet-pause"),
                        (value) => value === "Resume",
                    ),
                ).toBe("Resume")
                expect(
                    await waitUntil(
                        () => host.text("fleet-notice-title"),
                        (value) => value === "Fleet loop paused.",
                    ),
                ).toBe("Fleet loop paused.")
                expect(
                    await waitUntil(
                        () => host.text("fleet-notice-text"),
                        (value) => value === "paused by workflow fixture",
                    ),
                ).toBe("paused by workflow fixture")
                const snapshot = boardPort.snapshot()
                expect(snapshot.controls).toMatchObject({ paused: true, pauseCalls: 1 })
                expect(snapshot.status).toMatchObject({ paused: true, paused_reason: "paused by workflow fixture" })
                expect(snapshot.loop.paused).toBe(true)
                await captureStage(host, artifacts, "fleet-paused", "Fleet paused from the toolbar")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "restarts the loop from the sidebar toolbar and reports the restart",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "restart-loop-sidebar")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)
                server.clearRpcCalls()

                // Act
                await host.clickKey("fleet-loop")
                await host.waitForKey("host-select-option-2")
                await host.clickKey("host-select-option-2")
                await host.waitForKey("host-confirm-dialog")
                await host.clickKey("host-confirm-confirm")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "Fleet loop restarted.",
                    ),
                ).toBe("Fleet loop restarted.")
                expect(await host.attribute("host-toast", "data-variant")).toBe("success")
                expect(
                    server.rpcCalls().some((call) => call.method === "restart_loop" && call.directory === "/workspace"),
                ).toBe(true)
                expect(
                    await waitUntil(
                        () => host.text("fleet-loop"),
                        (value) => value.includes("Fleet loop running"),
                    ),
                ).toContain("Fleet loop running")
                expect(boardPort.snapshot().loop).toEqual({
                    paused: false,
                    ticks: 0,
                    session: "ses_loop_restart",
                    running: true,
                })
                await captureStage(host, artifacts, "restart-loop-sidebar", "Loop restarted from the sidebar toolbar")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "restarts the loop from the popup toolbar and reports the restart",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "restart-loop-popup")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=popup`)
                await host.waitForKey("host-command-open")
                await host.clickKey("host-command-open")
                await host.waitForKey("host-dialog-board")
                await host.waitForKey("fleet-card-T-0101")
                await host.waitForKey("fleet-loop")
                server.clearRpcCalls()

                // Act
                await host.clickKey("fleet-loop")
                await host.waitForKey("host-select-option-2")
                await host.clickKey("host-select-option-2")
                await host.waitForKey("host-confirm-dialog")
                await host.clickKey("host-confirm-confirm")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "Fleet loop restarted.",
                    ),
                ).toBe("Fleet loop restarted.")
                expect(await host.attribute("host-toast", "data-variant")).toBe("success")
                expect(
                    server.rpcCalls().some((call) => call.method === "restart_loop" && call.directory === "/workspace"),
                ).toBe(true)
                expect(
                    await waitUntil(
                        () => host.text("fleet-loop"),
                        (value) => value.includes("Fleet loop running"),
                    ),
                ).toContain("Fleet loop running")
                await captureStage(host, artifacts, "restart-loop-popup", "Loop restarted from the popup toolbar")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "claims a task through the task-actions select dialog and owner prompt",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "claim-task")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-fleet-actions")
                await host.waitForKey("host-select-dialog")
                await waitUntil(
                    () => host.text("host-select-title"),
                    (title) => title === "Fleet actions",
                )
                await host.clickKey("host-select-option-3")
                await host.waitForKey("host-select-dialog")
                await waitUntil(
                    () => host.text("host-select-title"),
                    (title) => title === "Task actions",
                )
                await host.clickKey("host-select-option-1")
                await host.waitForKey("host-select-dialog")
                await waitUntil(
                    () => host.text("host-select-title"),
                    (title) => title === "T-0102 · Backlog beta",
                )
                await host.clickKey("host-select-option-1")
                await host.waitForKey("host-prompt-dialog")
                await waitUntil(
                    () => host.text("host-prompt-title"),
                    (title) => title === "Claim owner",
                )
                await host.clickKey("host-prompt-confirm")

                // Assert
                await host.waitForKey("host-toast")
                expect(
                    await waitUntil(
                        () => host.text("host-toast"),
                        (value) => value === "T-0102 claimed",
                    ),
                ).toBe("T-0102 claimed")
                expect(await waitForCards(host, "doing", ["T-0102"])).toEqual(["T-0102"])
                expect(await waitForCards(host, "backlog", ["T-0103", "T-0101"])).toEqual(["T-0103", "T-0101"])
                expect(await host.text("fleet-card-status-T-0102")).toBe("In progress")
                const snapshot = boardPort.snapshot()
                expect(snapshot.tasks.find((task) => task.id === "T-0102")).toMatchObject({
                    status: "doing",
                    owner: "tui",
                    owner_session: "tui",
                })
                expect(snapshot.status.counts).toMatchObject({ backlog: 2, doing: 1 })
                await captureStage(host, artifacts, "task-claimed", "Task T-0102 claimed into doing")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "switches between the side panel and popup view with the view control",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "switch-view")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-switch-view")

                // Assert
                await host.waitForKey("host-dialog-board")
                await host.waitForKey("fleet-title")
                expect(await host.exists("host-panel")).toBe(false)
                expect(await host.text("fleet-title")).toBe("Fleet board")
                expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                    "T-0102",
                    "T-0103",
                    "T-0101",
                ])
                const snapshot = boardPort.snapshot()
                expect(snapshot.tasks).toHaveLength(6)
                expect(snapshot.status.counts).toMatchObject({ backlog: 3, ready: 3 })
                await captureStage(host, artifacts, "popup-view", "Fleet board switched to the popup view")
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the Fleet board as a forced popup in the narrow popup layout",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "narrow-popup")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=popup&width=360`)
                await host.waitForKey("host-command-open")
                const before = boardPort.snapshot()

                // Act
                await host.clickKey("host-command-open")

                // Assert
                await host.waitForKey("host-dialog-board")
                await host.waitForKey("fleet-title")
                await host.waitForKey("fleet-switch-view")
                expect(await host.exists("host-panel")).toBe(false)
                expect(await host.text("fleet-title")).toBe("Fleet board")
                expect(await host.text("fleet-switch-view")).toBe("Popup only")
                expect(await host.attribute("fleet-switch-view", "data-disabled")).toBe("true")
                expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                    "T-0102",
                    "T-0103",
                    "T-0101",
                ])
                expect(await waitForCards(host, "ready", ["T-0202", "T-0203", "T-0201"])).toEqual([
                    "T-0202",
                    "T-0203",
                    "T-0201",
                ])
                const after = boardPort.snapshot()
                expect(after.tasks).toEqual(before.tasks)
                expect(after.status).toEqual(before.status)
                expect(after.loop).toEqual(before.loop)
                expect(after.controls).toEqual(before.controls)
                await captureStage(
                    host,
                    artifacts,
                    "narrow-popup",
                    "Fleet board opened as a forced popup in the narrow popup layout",
                )
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the Fleet board as a forced popup in a wide session with no shell tab",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "no-shell-tab-popup")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await host.navigate(`${server.url}/?mode=no-shell-tab`)
                await host.waitForKey("host-command-open")
                const before = boardPort.snapshot()

                // Act
                await host.clickKey("host-command-open")

                // Assert
                await host.waitForKey("host-dialog-board")
                await host.waitForKey("fleet-title")
                await host.waitForKey("fleet-switch-view")
                expect(await host.exists("host-panel")).toBe(false)
                expect(await host.text("fleet-title")).toBe("Fleet board")
                expect(await host.text("fleet-switch-view")).toBe("Popup only")
                expect(await host.attribute("fleet-switch-view", "data-disabled")).toBe("true")
                expect(await waitForCards(host, "backlog", ["T-0102", "T-0103", "T-0101"])).toEqual([
                    "T-0102",
                    "T-0103",
                    "T-0101",
                ])
                expect(await waitForCards(host, "ready", ["T-0202", "T-0203", "T-0201"])).toEqual([
                    "T-0202",
                    "T-0203",
                    "T-0201",
                ])
                const after = boardPort.snapshot()
                expect(after.tasks).toEqual(before.tasks)
                expect(after.status).toEqual(before.status)
                expect(after.loop).toEqual(before.loop)
                expect(after.controls).toEqual(before.controls)
                await captureStage(
                    host,
                    artifacts,
                    "no-shell-tab-popup",
                    "Fleet board opened as a forced popup in a wide session with no shell tab",
                )
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the project rules panel and reports the isolated fixture rules list",
        async () => {
            // Arrange
            const artifacts = createArtifacts("desktop-workflow", "rules-panel")
            const boardPort = createWorkflowBoardPort()
            const server = await startPluginHostServer({ boardPort })
            let failed = true
            try {
                await openBoard(host, server)

                // Act
                await host.clickKey("fleet-fleet-actions")
                await host.waitForKey("host-select-dialog")
                await waitUntil(
                    () => host.text("host-select-title"),
                    (title) => title === "Fleet actions",
                )
                await host.clickKey("host-select-option-4")

                // Assert
                await host.waitForKey("fleet-rules-panel")
                expect(await host.text("fleet-rules-title")).toBe("Project rules")
                await host.waitForKey("fleet-rule-R-0001")
                expect(await host.exists("fleet-rules-empty")).toBe(false)
                expect(await host.text("fleet-rule-id-R-0001")).toBe("R-0001")
                expect(await host.text("fleet-rule-title-R-0001")).toBe("Workflow fixture rule")
                expect(await host.text("fleet-rule-meta-R-0001")).toBe("must · requirement")
                expect(await host.text("fleet-rule-enforcement-R-0001")).toBe("review")
                expect(await host.text("fleet-rule-scope-R-0001")).toBe("plugin/test/e2e")
                expect(await host.text("fleet-rule-check-R-0001")).toBe("check: npm run test:e2e")
                expect(await host.text("fleet-rule-source-R-0001")).toBe("source: user")
                expect(await host.text("fleet-rule-text-R-0001")).toBe(
                    "End-to-end workflows keep their fixture state isolated.",
                )
                const rulesCall = boardPort.snapshot().calls.find((call) => call.method === "rules")
                expect(rulesCall?.params).toEqual({ include_inactive: false })
                await captureStage(
                    host,
                    artifacts,
                    "rules-panel",
                    "Project rules panel opened with fixture rule R-0001",
                )
                failed = false
            } finally {
                try {
                    await server.close()
                } finally {
                    await finishDesktopScenario(host, artifacts, failed)
                }
            }
        },
        TEST_TIMEOUT_MS,
    )
    describe("task detail dismissal across layouts", () => {
        // Each scenario keeps its screenshots so the click and Esc states can
        // be reviewed per layout.
        async function dismissScenario(
            scenario: string,
            run: (server: PluginHostServer, artifacts: ScenarioArtifacts) => Promise<void>,
        ): Promise<void> {
            const artifacts = createArtifacts("desktop-workflow", scenario)
            const server = await startPluginHostServer({ boardPort: createWorkflowBoardPort() })
            let failed = true
            try {
                await run(server, artifacts)
                failed = false
            } finally {
                await server.close()
                if (failed) await finishDesktopScenario(host, artifacts, true)
            }
        }

        async function dialogKeys(): Promise<{ board: boolean; task: boolean; panel: boolean }> {
            await delay(400)
            return {
                board: await host.exists("host-dialog-board"),
                task: await host.exists("host-dialog-task"),
                panel: await host.exists("host-panel"),
            }
        }

        it(
            "closes the task dialog on Esc without a board popup over the open side panel",
            async () => {
                await dismissScenario("dismiss-sidebar", async (server, artifacts) => {
                    // Arrange: popup preferred, then the panel opened from the host rail.
                    await openBoard(host, server)
                    await host.clickKey("fleet-switch-view")
                    await host.waitForKey("host-dialog-board")
                    await host.evaluate("globalThis.__fleetHost.dialog.Close()")
                    await host.evaluate('globalThis.__fleetHost.layout.TogglePanel("fleet")')
                    await host.waitForKey("fleet-card-T-0101")
                    await host.clickKey("fleet-card-T-0101")
                    await host.waitForKey("host-dialog-task")
                    await captureStage(host, artifacts, "after-click", "task detail opened over the side panel")

                    // Act
                    await host.evaluate("globalThis.__fleetHost.dismissDialog()")

                    // Assert
                    const keys = await dialogKeys()
                    await captureStage(host, artifacts, "after-esc", "task dialog dismissed with the panel open")
                    expect(keys).toEqual({ board: false, task: false, panel: true })
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "restores the board popup on Esc in popup layout",
            async () => {
                await dismissScenario("dismiss-popup", async (server, artifacts) => {
                    // Arrange
                    await host.navigate(`${server.url}/?mode=popup`)
                    await host.waitForKey("host-command-open")
                    await host.clickKey("host-command-open")
                    await host.waitForKey("fleet-card-T-0101")
                    await host.clickKey("fleet-card-T-0101")
                    await host.waitForKey("host-dialog-task")
                    await captureStage(host, artifacts, "after-click", "task detail dialog in popup layout")

                    // Act
                    await host.evaluate("globalThis.__fleetHost.dismissDialog()")

                    // Assert
                    const keys = await dialogKeys()
                    await captureStage(host, artifacts, "after-esc", "board popup restored after Esc")
                    expect(keys).toEqual({ board: true, task: false, panel: false })
                })
            },
            TEST_TIMEOUT_MS,
        )
    })
})
