import { describe, expect, it } from "vitest"
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import type { WorkflowBoardSnapshot } from "./harness/board-data.ts"
import type { ScreenPoint } from "./harness/screen.ts"
import { launchTuiHost, supportsRealTerminalHost, type TuiTerminalHost } from "./harness/terminal-host.ts"

// True external-boundary integration tests (R-0003): each scenario launches
// the real OpenTUI/Solid Fleet TUI inside a pseudoterminal, drives it with
// terminal mouse/keyboard input, and observes both the rendered terminal screen
// and the isolated workflow fixture state persisted by the host fixture. No
// user OpenCode layout or drafts.sqlite state is touched (R-0016).

const TEST_TIMEOUT_MS = 45000

type ScenarioArtifacts = {
    dir: string
    log(step: string, detail?: string): void
    write(name: string, data: string | Buffer): void
}

type TuiScenarioContext = {
    host: TuiTerminalHost
    statePath: string
    artifacts: ScenarioArtifacts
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

function delay(ms: number): Promise<void> {
    return new Promise((resolveDelay) => setTimeout(resolveDelay, ms))
}

async function waitForState(
    statePath: string,
    predicate: (snapshot: WorkflowBoardSnapshot) => boolean,
    timeoutMs = 15000,
): Promise<WorkflowBoardSnapshot> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        try {
            const snapshot = JSON.parse(readFileSync(statePath, "utf8")) as WorkflowBoardSnapshot
            if (predicate(snapshot)) return snapshot
        } catch {
            // The fixture writes atomically; retry until the first snapshot is present.
        }
        if (Date.now() >= deadline) throw new Error("timed out waiting for the TUI fixture state snapshot")
        await delay(30)
    }
}

async function locate(host: TuiTerminalHost, needle: string, occurrence = 0): Promise<ScreenPoint> {
    await host.screen.flush()
    const point = host.findText(needle, occurrence)
    if (!point) throw new Error(`missing "${needle}" in the rendered TUI.\n${host.text()}`)
    return point
}

async function clickText(host: TuiTerminalHost, needle: string, occurrence = 0): Promise<void> {
    await host.sync()
    const point = await locate(host, needle, occurrence)
    // Deliver the press and release as separate real terminal events with a
    // frame sync between them so a press-triggered state update is rendered
    // before the matching release arrives, just like a physical click.
    host.press(point)
    await host.sync()
    host.release(point)
    await host.sync()
}

function expectReadOnlyFixtureStateUnchanged(after: WorkflowBoardSnapshot, initial: WorkflowBoardSnapshot): void {
    // Opening detail, filtering, and switching views are read-only journeys:
    // the persisted board, loop, and control state must stay identical. Only
    // the call journal grows as the UI refreshes its queries.
    expect(after.tasks).toEqual(initial.tasks)
    expect(after.status).toEqual(initial.status)
    expect(after.loop).toEqual(initial.loop)
    expect(after.loopState).toEqual(initial.loopState)
    expect(after.stats).toEqual(initial.stats)
    expect(after.controls).toEqual(initial.controls)
}

async function waitForPromptReady(host: TuiTerminalHost, title: string): Promise<void> {
    // Wait for the prompt title and Submit action to be rendered, then ack a
    // frame so the dialog and its keybinding layer are active without relying
    // on a fixed sleep.
    await host.waitForText(title)
    await host.waitForText("Submit")
    await host.sync()
}

async function waitForFocused(host: TuiTerminalHost, label: string, timeoutMs = 15000): Promise<void> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        await host.screen.flush()
        if (host.screen.lines().some((line) => line.includes("┃") && line.includes(label))) return
        if (Date.now() >= deadline) {
            throw new Error(`timed out waiting for "${label}" to be focused in the dialog.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function runTuiScenario(
    scenario: string,
    run: (context: TuiScenarioContext) => Promise<void>,
    options: { command?: string; view?: "panel" | "popup" } = {},
): Promise<void> {
    const artifacts = createArtifacts("tui-workflow", scenario)
    const tempDirectory = mkdtempSync(join(tmpdir(), "oc-fleet-tui-workflow-"))
    const statePath = join(tempDirectory, "state.json")
    let host: TuiTerminalHost | undefined
    let failed = true
    try {
        host = await launchTuiHost({
            timeoutMs: 15000,
            statePath,
            rows: 100,
            command: options.command,
            view: options.view,
        })
        if (options.command) {
            await host.waitForText("Fleet settings")
            artifacts.write("settings-open.txt", host.text())
            artifacts.log("settings-open", "Settings opened through the registered /fleet command")
        } else {
            await host.waitForText("Fleet board")
            await host.waitForText("T-0102")
            await host.waitForText("[ host panel: panel ]")
            // Wait for the status-driven header block before locating cards so a
            // click never uses coordinates from the pre-status loading frame.
            await host.waitForText("needs tick: no")
            artifacts.write("board-open.txt", host.text())
            artifacts.log("board-open", "Fleet board opened in the real terminal host")
        }
        await run({ host, statePath, artifacts })
        failed = false
    } catch (error) {
        artifacts.log("failure", error instanceof Error ? error.message : String(error))
        if (host) artifacts.write("failure.txt", host.text())
        throw error
    } finally {
        try {
            if (host) await host.dispose()
        } finally {
            rmSync(tempDirectory, { recursive: true, force: true })
            finishArtifacts(artifacts, failed)
        }
    }
}

describe.skipIf(!supportsRealTerminalHost(process.platform))(
    "TUI click-through workflows through a real terminal",
    () => {
        it(
            "opens a task detail card and shows its status, owner, and metadata",
            async () => {
                await runTuiScenario("inspect-task-detail", async ({ host, statePath, artifacts }) => {
                    // Arrange
                    const initial = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)

                    // Act
                    await clickText(host, "T-0102")

                    // Assert
                    await host.waitForText("T-0102 · Backlog beta")
                    await host.waitForText("backlog · review 0/0")
                    await host.waitForText("owner      —")
                    expect(host.text()).toContain("Acceptance criteria")
                    const after = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)
                    expectReadOnlyFixtureStateUnchanged(after, initial)
                    artifacts.write("task-detail.txt", host.text())
                    artifacts.log("task-detail", "Task T-0102 detail opened from the board card")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "filters the board through the host filter prompt and shows matching cards",
            async () => {
                await runTuiScenario("filter-tasks", async ({ host, statePath, artifacts }) => {
                    // Arrange
                    const initial = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)

                    // Act
                    await clickText(host, "[ filter ]")
                    await host.waitForText("Filter tasks")
                    host.write("beta")
                    await host.sync()
                    await host.waitForText("beta")
                    host.key("enter")
                    await host.sync()

                    // Assert
                    await host.waitForText("[ filter: beta ]")
                    await host.waitForText("T-0102")
                    await host.waitForTextGone("T-0101")
                    await host.waitForTextGone("T-0201")
                    expect(host.text()).toContain("Ready beta")
                    const after = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)
                    expectReadOnlyFixtureStateUnchanged(after, initial)
                    artifacts.write("filtered.txt", host.text())
                    artifacts.log("filtered", "Board filtered to beta through the host prompt")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "runs a tick from the toolbar and records it in the UI and fixture state",
            async () => {
                await runTuiScenario("run-tick", async ({ host, statePath, artifacts }) => {
                    // Act
                    await clickText(host, "[ tick ]")

                    // Assert
                    const snapshot = await waitForState(statePath, (state) => state.controls.ticks === 1)
                    expect(snapshot.controls).toMatchObject({ ticks: 1, tickCalls: 1 })
                    expect(snapshot.loop).toEqual({ paused: false, ticks: 1 })
                    expect(snapshot.loopState.ticks).toBe(1)
                    await host.waitForText("ticks 1")
                    expect(host.text()).toContain("ticks 1")
                    artifacts.write("tick-started.txt", host.text())
                    artifacts.log("tick-started", "Forced tick started from the TUI toolbar")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "pauses the fleet from the toolbar and reflects the paused state in the UI and fixture state",
            async () => {
                await runTuiScenario("pause-fleet", async ({ host, statePath, artifacts }) => {
                    // Act
                    await clickText(host, "[ pause ]")

                    // Assert
                    const snapshot = await waitForState(statePath, (state) => state.controls.paused)
                    expect(snapshot.controls).toMatchObject({ paused: true, pauseCalls: 1 })
                    expect(snapshot.status).toMatchObject({ paused: true, paused_reason: "paused by workflow fixture" })
                    expect(snapshot.loop.paused).toBe(true)
                    await host.waitForText("[ resume ]")
                    await host.waitForText("PAUSED")
                    expect(host.text()).toContain("[ resume ]")
                    expect(host.text()).not.toContain("[ pause ]")
                    artifacts.write("paused.txt", host.text())
                    artifacts.log("paused", "Fleet paused from the TUI toolbar")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "resumes the fleet from the toolbar and returns the UI and fixture state to running",
            async () => {
                await runTuiScenario("resume-fleet", async ({ host, statePath, artifacts }) => {
                    // Arrange
                    await clickText(host, "[ pause ]")
                    await host.waitForText("[ resume ]")
                    await waitForState(statePath, (state) => state.controls.paused)

                    // Act
                    await clickText(host, "[ resume ]")

                    // Assert
                    const snapshot = await waitForState(statePath, (state) => !state.controls.paused)
                    expect(snapshot.controls).toMatchObject({ paused: false, resumeCalls: 1 })
                    expect(snapshot.status.paused).toBe(false)
                    expect(snapshot.loop.paused).toBe(false)
                    await host.waitForText("[ pause ]")
                    await host.waitForTextGone("PAUSED")
                    expect(host.text()).toContain("[ pause ]")
                    artifacts.write("resumed.txt", host.text())
                    artifacts.log("resumed", "Fleet resumed from the TUI toolbar")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "claims a task through the task-actions dialog and owner prompt",
            async () => {
                await runTuiScenario("claim-task", async ({ host, statePath, artifacts }) => {
                    // Arrange
                    await clickText(host, "T-0102")
                    await host.waitForText("T-0102 · Backlog beta")
                    await host.waitForText("backlog · review 0/0")

                    // Act
                    await clickText(host, "[ actions ]")
                    await waitForFocused(host, "Show detail")
                    host.key("down")
                    await host.sync()
                    await waitForFocused(host, "Claim task")
                    host.key("enter")
                    await host.sync()
                    await waitForPromptReady(host, "Claim owner")
                    host.key("enter")
                    await host.sync()

                    // Assert
                    const snapshot = await waitForState(statePath, (state) =>
                        state.tasks.some((task) => task.id === "T-0102" && task.status === "doing"),
                    )
                    expect(snapshot.tasks.find((task) => task.id === "T-0102")).toMatchObject({
                        status: "doing",
                        owner: "tui",
                        owner_session: "tui",
                    })
                    expect(snapshot.status.counts).toMatchObject({ backlog: 2, doing: 1 })
                    await host.waitForText("doing · review 0/0")
                    await host.waitForText("owner      tui")
                    expect(host.text()).toContain("doing · review 0/0")
                    artifacts.write("task-claimed.txt", host.text())
                    artifacts.log("task-claimed", "Task T-0102 claimed through the TUI actions dialog")
                })
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "toggles between panel and popup views with the keyboard shortcut",
            async () => {
                await runTuiScenario("toggle-view", async ({ host, statePath, artifacts }) => {
                    // Arrange
                    const initial = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)
                    await host.waitForText("[ host panel: panel ]")

                    // Act
                    host.write("v")
                    await host.sync()

                    // Assert
                    await host.waitForText("[ view: popup ]")
                    await host.waitForText("[ host panel: fullscreen ]")
                    expect(host.text()).toContain("[ view: popup ]")
                    const after = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)
                    expectReadOnlyFixtureStateUnchanged(after, initial)
                    artifacts.write("popup-view.txt", host.text())
                    artifacts.log("popup-view", "Fleet board switched to popup view")
                })
            },
            TEST_TIMEOUT_MS,
        )

        async function runTuiSettingsJourney(scenario: string, view: "panel" | "popup", restart: boolean) {
            await runTuiScenario(
                scenario,
                async ({ host, statePath, artifacts }) => {
                    // Arrange: the registered /fleet settings command opens the menu over the board.
                    const initial = await waitForState(statePath, (snapshot) => snapshot.tasks.length === 6)
                    await host.waitForText("Fleet settings")
                    await host.waitForText(view === "panel" ? "[ host panel: panel ]" : "[ host panel: fullscreen ]")
                    expect(host.text()).toContain("fleet: p/a-model")
                    expect(host.text()).toContain("architect: p/b-model · effort high · overridden glob")
                    expect(host.text()).toContain("primary: p/b-model · effort medium")
                    expect(host.text()).toContain("Recover loop")
                    expect(host.text()).toContain("Restart Fleet loop")
                    expect(initial.modelSelections.needs_recovery).toBe(true)

                    // Act: try an invalid typed model, then save a valid effort and recover the loop.
                    await clickText(host, "primary: p/b-model · effort medium")
                    await host.waitForText("Change")
                    await clickText(host, "Model")
                    await host.waitForText("Model for primary")
                    expect(host.text()).toContain("p/a-model")
                    expect(host.text()).toContain("p/b-model")
                    expect(host.text()).toContain("p/c-model")
                    expect(host.text()).toContain("Other model…")
                    await clickText(host, "Other model…")
                    await host.waitForText("Model for primary")
                    host.write("x")
                    await host.sync()
                    host.key("enter")
                    await host.sync()

                    // Assert: the rejection reason is shown and the saved state is unchanged.
                    const rejected = await waitForState(
                        statePath,
                        (snapshot) =>
                            snapshot.calls.filter((call) => call.method === "set_model_selections").length === 1,
                    )
                    expect(rejected.modelSelections.roles.find((role) => role.role === "primary")).toMatchObject({
                        model: "p/b-model",
                        effort: "medium",
                    })
                    expect(rejected.calls.find((call) => call.method === "set_model_selections")?.params).toEqual({
                        models: { primary: "p/b-modelx" },
                    })
                    await host.waitForText("Fleet settings")
                    expect(host.text()).toContain("Settings not saved")
                    expect(host.text()).toContain("not in the model catalog")
                    artifacts.write("settings-invalid.txt", host.text())
                    artifacts.log("settings-invalid", "Invalid model rejected with the engine reason")

                    await clickText(host, "primary: p/b-model · effort medium")
                    await host.waitForText("Change")
                    await clickText(host, "Effort")
                    await host.waitForText("Effort for primary")
                    expect(host.text()).toContain("low")
                    expect(host.text()).toContain("medium")
                    expect(host.text()).toContain("high")
                    expect(host.text()).toContain("Default")
                    await clickText(host, "high")
                    await host.waitForText("Loop recovery needed")
                    expect(host.text()).toContain("Apply the configured models now?")
                    await clickText(host, "Recover")
                    const recovered = await waitForState(statePath, (snapshot) =>
                        snapshot.calls.some((call) => call.method === "model_recover"),
                    )
                    expect(recovered.modelSelections.needs_recovery).toBe(false)
                    expect(recovered.modelSelections.roles.find((role) => role.role === "primary")).toMatchObject({
                        model: "p/b-model",
                        effort: "high",
                    })
                    await host.waitForText("Fleet settings")
                    await host.waitForTextGone("Recover loop")
                    expect(host.text()).not.toContain("Loop recovery needed")
                    artifacts.write("settings-recovered.txt", host.text())
                    artifacts.log("settings-recovered", "Loop recovery applied from the settings flow")

                    if (restart) {
                        await clickText(host, "Restart Fleet loop")
                        await host.waitForText("Restart loop")
                        expect(host.text()).toContain("Replace the live Fleet loop with a fresh one?")
                        await clickText(host, "Confirm")
                        await waitForState(statePath, (snapshot) =>
                            snapshot.calls.some((call) => call.method === "loop_restart"),
                        )
                        await host.waitForText("Fleet settings")
                    }

                    await clickText(host, "worker: p/a-model")
                    await host.waitForText("Model for worker")
                    await clickText(host, "p/c-model")
                    const saved = await waitForState(
                        statePath,
                        (snapshot) =>
                            snapshot.modelSelections.roles.find((role) => role.role === "worker")?.model ===
                            "p/c-model",
                    )
                    expect(
                        saved.calls.filter((call) => call.method === "set_model_selections").map((call) => call.params),
                    ).toEqual([
                        { models: { primary: "p/b-modelx" } },
                        { efforts: { primary: "high" } },
                        { models: { worker: "p/c-model" } },
                    ])
                    expect(saved.calls.filter((call) => call.method === "model_recover")).toHaveLength(1)
                    expect(saved.calls.filter((call) => call.method === "loop_restart")).toHaveLength(restart ? 1 : 0)
                    await host.waitForText("Fleet settings")
                    await host.waitForText("worker: p/c-model")
                    artifacts.write("settings-updated.txt", host.text())
                    artifacts.log("settings-updated", "Valid worker model saved through the engine operation")
                },
                { command: "settings", view },
            )
        }

        it(
            "opens settings in the panel layout, shows effective values, rejects an invalid model, and recovers the loop",
            async () => {
                await runTuiSettingsJourney("settings-panel", "panel", false)
            },
            TEST_TIMEOUT_MS,
        )

        it(
            "opens settings in the popup layout, shows effective values, rejects an invalid model, recovers and restarts the loop",
            async () => {
                await runTuiSettingsJourney("settings-popup", "popup", true)
            },
            TEST_TIMEOUT_MS,
        )
    },
)
