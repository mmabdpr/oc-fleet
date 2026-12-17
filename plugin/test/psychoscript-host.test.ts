import assert from "node:assert/strict"
import test from "node:test"
import {
    createFailingLayoutHostFixture,
    createFailingRpcHostFixture,
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
    defaultRpcOutput,
    findUiNode,
    loadPsychoscript,
    psychoscriptPath,
    PsychoscriptHostUnavailableError,
    type BoardTask,
    type FakeHostResponse,
    type FakeTask,
    type FakeUiNode,
    type FakeView,
    type HostFixtureOptions,
    type HostModule,
    type PsychoscriptCommandSpec,
    type PsychoscriptDialogSpec,
    type PsychoscriptHostContext,
    type PsychoscriptHostFixture,
    type PsychoscriptPanelProps,
    type PsychoscriptPanelSpec,
    type RpcCallRecord,
} from "./support/psychoscript.ts"

// Boundary kind (R-0003): true external-boundary integration against the
// pinned Psychoscript host contract. The host fixture models the documented
// host surface (defineWindow, ctx services, AddPanel/AddCommand/AddDialog,
// Layout, Dialog, Tabs, Toast, Server, signal, task) without importing or
// mocking unowned host types. Inner model, controller, and view behavior is
// exercised separately with owned ports and contract tests.

type WindowHalf = {
    kind: "window"
    setup(ctx: PsychoscriptHostContext): void
}

// The installed Psychoscript VM exposes bare globals declared by the host
// contract (`task`) and has no Node `globalThis`. Match that scope by passing
// `task` as a bare global and shadowing `globalThis` with undefined.
function loadWindowHalf(task: FakeTask["task"]): WindowHalf {
    return loadPsychoscript<WindowHalf>(psychoscriptPath("init.js"), {
        modules: {
            "@opencode/plugin": {
                defineWindow(setup: (ctx: PsychoscriptHostContext) => void): WindowHalf {
                    return { kind: "window", setup }
                },
            },
            "@opencode/ui": createFakeUi(),
        },
        globals: { task, globalThis: undefined },
    })
}

function startPlugin(
    fixture: PsychoscriptHostFixture = createPsychoscriptHostFixture(),
    taskFixture: FakeTask = createFakeTask(),
): {
    fixture: PsychoscriptHostFixture
    task: FakeTask
    panel: PsychoscriptPanelSpec
    dialog: PsychoscriptDialogSpec
    commands: PsychoscriptCommandSpec[]
    command(id: string): PsychoscriptCommandSpec
} {
    loadWindowHalf(taskFixture.task).setup(fixture.ctx)
    const panel = fixture.panels[0]
    const dialog = fixture.dialogs[0]
    if (!panel || !dialog) throw new Error("plugin did not register its panel and dialog")
    return {
        fixture,
        task: taskFixture,
        panel,
        dialog,
        commands: fixture.commands,
        command(id) {
            const found = fixture.commands.find((entry) => entry.id === id)
            if (!found) throw new Error(`missing command: ${id}`)
            return found
        },
    }
}

const props: PsychoscriptPanelProps = { sessionId: "ses_main", directory: "/repo" }
const routed: { id: string; directory: string } = { id: "ses_main", directory: "/repo" }

function renderedNode(panel: PsychoscriptPanelSpec, view: FakeView = createFakeView().view): FakeUiNode {
    const node = panel.render(view, props)
    if (!node) throw new Error("panel render returned no node")
    return node
}

async function activateButton(
    panel: PsychoscriptPanelSpec,
    task: FakeTask,
    key: string,
    view: FakeView = createFakeView().view,
): Promise<void> {
    const node = renderedNode(panel, view)
    const button = findUiNode(node, key)
    const onPress = button?.props.onPress
    if (typeof onPress !== "function") throw new Error(`missing button handler: ${key}`)
    onPress()
    await task.runAll()
}

function rpcWith(overrides: Record<string, unknown>): HostFixtureOptions["rpc"] {
    return (call: RpcCallRecord): FakeHostResponse => {
        const key = call.method === "call" ? String(call.input.method) : call.method
        if (Object.prototype.hasOwnProperty.call(overrides, key)) {
            const entry = overrides[key]
            const output = typeof entry === "function" ? (entry as (record: RpcCallRecord) => unknown)(call) : entry
            return { ok: true, status: 200, json: { output }, text: "" }
        }
        return { ok: true, status: 200, json: { output: defaultRpcOutput(call) }, text: "" }
    }
}

const sampleTask: BoardTask = {
    id: "T-0001",
    title: "Migrate board view",
    status: "ready",
    priority: 1,
    size: "M",
    risk: "standard",
    owner: "worker",
    updated_at: "2026-01-02T00:00:00Z",
    created_at: "2026-01-01T00:00:00Z",
    review_count: 2,
    approvals: 1,
    lease_expired: true,
    integrated_at: "2026-01-03T00:00:00Z",
    deps: ["T-0000"],
    delivery: {
        pull_request_number: 42,
        checks_state: "passing",
        review_state: "approved",
        stack_parent_id: "T-0000",
        stack_order: 2,
        base_branch: "dev",
        checks_passing: 4,
        checks_total: 4,
        checks_pending: 0,
        checks_failing: 0,
        merged: true,
        url: "https://example.test/pr/42",
    },
}

test("the plugin registers one panel, one dialog, and palette commands for every session layout", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const task = createFakeTask()

    // Act
    const { panel, dialog, commands, command } = startPlugin(fixture, task)

    // Assert
    assert.equal(fixture.panels.length, 1)
    assert.equal(fixture.dialogs.length, 1)
    assert.equal(commands.length, 7)
    assert.equal(fixture.contributions.length, 9)
    assert.equal(fixture.routedListeners.length, 1)
    assert.equal(task.queue.length, 0)
    assert.equal(panel.id, "fleet")
    assert.equal(panel.title, "Fleet")
    assert.equal(panel.description, "Fleet board")
    assert.equal(panel.icon, "window-analytics")
    assert.equal(panel.order, 40)
    assert.deepEqual(panel.mobile, { title: "Fleet", order: 40, kind: "drawer", icon: "window-analytics" })
    assert.equal(typeof panel.render, "function")
    assert.equal(typeof panel.onFocus, "function")
    assert.deepEqual(
        { id: dialog.id, title: dialog.title, size: dialog.size },
        { id: "board", title: "Fleet board", size: "x-large" },
    )
    assert.deepEqual(
        commands.map((entry) => entry.id),
        ["open", "view", "run", "add", "pause", "resume", "context"],
    )
    assert.deepEqual(
        {
            id: command("open").id,
            title: command("open").title,
            description: command("open").description,
            keywords: command("open").keywords,
            section: command("open").section,
            slash: command("open").slash,
            requiresSession: command("open").requiresSession,
        },
        {
            id: "open",
            title: "Fleet: Toggle panel",
            description: "Open the Fleet board panel in any layout",
            keywords: "fleet board tasks",
            section: "session",
            slash: { name: "fleet" },
            requiresSession: undefined,
        },
    )
})

test("the palette command toggles the Fleet panel in the Inbox layout with no routed session", () => {
    // Arrange: the fixture starts with no routed session, as in the Inbox layout.
    const { fixture, task, command } = startPlugin()

    // Act
    command("open").run()

    // Assert
    assert.deepEqual(fixture.layoutCalls, [{ panelId: "fleet", options: { transition: "default" } }])
    assert.equal(fixture.rpcCalls.length, 0)
    assert.equal(task.queue.length, 0)
})

test("the palette command surfaces layout service failures from the command failure double", () => {
    // Arrange
    const { fixture, command } = startPlugin(createFailingLayoutHostFixture())
    let failure: unknown

    // Act
    try {
        command("open").run()
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof PsychoscriptHostUnavailableError)
    assert.equal(failure.message, "layout service unavailable")
    assert.deepEqual(fixture.layoutCalls, [{ panelId: "fleet", options: { transition: "default" } }])
})

test("the generic workspace command opens the side panel and loads the board through query ports", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin(
        createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] }),
    )

    // Act
    command("open").run()
    await task.runAll()

    // Assert
    assert.deepEqual(fixture.layoutOpenCalls, [
        { panelId: "fleet", options: { sessionId: "ses_main", transition: "default" } },
    ])
    assert.deepEqual(fixture.dialogCalls, [])
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            { method: "ensure", input: { root: "/repo" }, directory: "/repo" },
            { method: "loop", input: { root: "/repo" }, directory: "/repo" },
            {
                method: "call",
                input: { root: "/repo", method: "board_tasks", params: {} },
                directory: "/repo",
            },
            {
                method: "call",
                input: { root: "/repo", method: "status", params: {} },
                directory: "/repo",
            },
            { method: "loop", input: { root: "/repo" }, directory: "/repo" },
        ],
    )
})

test("an Inbox routed session without a shell tab falls back to the layout-independent popup", async () => {
    // Arrange: routed session exists but the Inbox layout has no session tab.
    const { fixture, task, command } = startPlugin(createPsychoscriptHostFixture({ routed, narrow: false, tabs: [] }))

    // Act
    command("open").run()
    await task.runAll()

    // Assert
    assert.deepEqual(fixture.layoutOpenCalls, [])
    assert.deepEqual(
        fixture.dialogCalls.filter((call) => call.kind === "open"),
        [{ kind: "open", id: "board", data: { sessionId: "ses_main", directory: "/repo" } }],
    )
    assert.ok(fixture.rpcCalls.some((call) => call.method === "call" && call.input.method === "board_tasks"))
})

test("a narrow layout routes the board to the popup even when a shell tab exists", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin(
        createPsychoscriptHostFixture({ routed, narrow: true, tabs: [{ sessionId: "ses_main" }] }),
    )

    // Act
    command("open").run()
    await task.runAll()

    // Assert
    assert.equal(fixture.layoutOpenCalls.length, 0)
    assert.equal(fixture.dialogCalls[0]?.kind, "open")
    assert.equal(fixture.dialogCalls[0]?.id, "board")
})

test("the idle panel renders board controls through the host UI adapter", () => {
    // Arrange
    const { panel } = startPlugin()
    const viewFixture = createFakeView()

    // Act
    const node = renderedNode(panel, viewFixture.view)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0" }])
    assert.equal(node.type, "col")
    assert.equal(node.props.key, "fleet-panel")
    assert.equal(node.props.pad, 12)
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-directory")?.text, "/repo")
    assert.equal(findUiNode(node, "fleet-refresh")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-run")?.props.disabled, true)
    assert.equal(findUiNode(node, "fleet-pause")?.props.disabled, true)
    assert.equal(findUiNode(node, "fleet-resume")?.props.disabled, true)
    assert.equal(findUiNode(node, "fleet-sync")?.props.pressed, true)
    assert.equal(findUiNode(node, "fleet-sync")?.props.text, "Sync: on")
    assert.equal(findUiNode(node, "fleet-column-loading-ready")?.text, "loading…")
})

test("a mobile panel render uses compact spacing", () => {
    // Arrange
    const { panel } = startPlugin()
    const mobileProps: PsychoscriptPanelProps = { ...props, placement: "mobile" }

    // Act
    const node = panel.render(createFakeView().view, mobileProps)

    // Assert
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(node?.props.pad, 8)
})

test("focusing the panel schedules a refresh task", () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()

    // Act
    panel.onFocus?.(props)

    // Assert
    assert.equal(task.queue.length, 1)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("running the focus refresh ensures the workspace then loads board state through query ports", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)

    // Act
    await task.runAll()

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            rpcId: call.rpcId,
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            { rpcId: "oc-fleet", method: "ensure", input: { root: "/repo" }, directory: "/repo" },
            { rpcId: "oc-fleet", method: "loop", input: { root: "/repo" }, directory: "/repo" },
            {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "board_tasks", params: {} },
                directory: "/repo",
            },
            {
                rpcId: "oc-fleet",
                method: "call",
                input: { root: "/repo", method: "status", params: {} },
                directory: "/repo",
            },
            { rpcId: "oc-fleet", method: "loop", input: { root: "/repo" }, directory: "/repo" },
        ],
    )
    assert.equal(fixture.signalFires(), 4)
    assert.equal(task.queue.length, 0)
})

test("the panel renders loaded board columns and enabled controls after refresh", async () => {
    // Arrange
    const { panel, task } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()
    const viewFixture = createFakeView()

    // Act
    const node = renderedNode(panel, viewFixture.view)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "4:4" }])
    assert.equal(findUiNode(node, "fleet-counts")?.text?.includes("0 ready"), true)
    assert.equal(findUiNode(node, "fleet-load")?.text, "load 0/1 (auto) · ok")
    assert.equal(findUiNode(node, "fleet-tick-line")?.text?.includes("needs tick: no"), true)
    assert.equal(findUiNode(node, "fleet-empty-ready")?.text, "No tasks")
    assert.equal(findUiNode(node, "fleet-run")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-pause")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-resume")?.props.disabled, false)
})

test("the panel renders task cards from the read model and opens detail through the show query", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [sampleTask] },
            show: { result: { ...sampleTask, acceptance: "View renders\nController dispatches command ports" } },
        }),
    })
    const { panel, task } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()
    const viewFixture = createFakeView()
    const node = renderedNode(panel, viewFixture.view)
    const card = findUiNode(node, "fleet-card-T-0001")
    const onPress = card?.props.onPress

    // Act
    if (typeof onPress !== "function") throw new Error("card has no press handler")
    onPress()
    await task.runAll()
    const detailNode = renderedNode(panel, createFakeView().view)

    // Assert
    assert.equal(findUiNode(node, "fleet-card-title-T-0001")?.text, "Migrate board view")
    assert.ok(String(findUiNode(node, "fleet-card-flags-T-0001")?.text).includes("PR #42"))
    assert.equal(findUiNode(detailNode, "fleet-detail-title")?.text, "Migrate board view")
    assert.equal(findUiNode(detailNode, "fleet-detail-line-acceptance-0")?.text, "View renders")
    assert.equal(findUiNode(detailNode, "fleet-detail-line-acceptance-1")?.text, "Controller dispatches command ports")
    const showCall = fixture.rpcCalls.find((call) => call.method === "call" && call.input.method === "show")
    assert.deepEqual(showCall?.input, { root: "/repo", method: "show", params: { id: "T-0001", reviews: true } })
})

test("the panel refresh button reloads the workspace through query ports", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-refresh")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => call.method),
        ["ensure", "loop", "call", "call", "loop", "ensure", "loop", "call", "call", "loop"],
    )
    assert.equal(fixture.signalFires(), 8)
})

test("the panel Run tick button sends a forced tick command and reloads the board", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-run")

    // Assert
    assert.deepEqual(fixture.rpcCalls[0], {
        rpcId: "oc-fleet",
        method: "tick",
        input: { root: "/repo", force: true },
        options: { directory: "/repo" },
    })
    assert.equal(
        fixture.rpcCalls.some((call) => call.input.method === "board_tasks"),
        true,
    )
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "tick started (ses_loop)", variant: "default" })
})

test("the panel Pause and Resume buttons send commands and toast success", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-pause")
    await activateButton(panel, task, "fleet-resume")

    // Assert
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "pause"),
        true,
    )
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "resume"),
        true,
    )
    assert.deepEqual(
        fixture.toastCalls.map((toast) => toast.title),
        ["Auto ticks paused.", "Auto ticks resumed."],
    )
})

test("the Add task button prompts and dispatches the add command through the command port", async () => {
    // Arrange
    let promptIndex = 0
    const promptAnswers = ["New task", "Done when tests pass"]
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            prompt() {
                return promptAnswers[promptIndex++] ?? null
            },
        },
    })
    const { panel, task } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-add")

    // Assert
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "prompt").length, 2)
    const addCall = fixture.rpcCalls.find((call) => call.method === "call" && call.input.method === "add")
    assert.deepEqual(addCall?.input, {
        root: "/repo",
        method: "add",
        params: { title: "New task", acceptance: "Done when tests pass", ready: true },
    })
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Task created.", variant: "success" })
})

test("the filter and sort controls update the in-process read model without write requests", async () => {
    // Arrange
    let promptResponse: string | null = "migrate"
    let selectResponse: string | null = "priority"
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
        dialog: {
            prompt() {
                return promptResponse
            },
            select() {
                return selectResponse
            },
        },
    })
    const { panel, task } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-search")
    await activateButton(panel, task, "fleet-sort-ready")
    const node = renderedNode(panel)
    const sortLabel = findUiNode(node, "fleet-sort-ready")?.props.text
    promptResponse = null
    selectResponse = null
    await activateButton(panel, task, "fleet-sort-flip-ready")
    await activateButton(panel, task, "fleet-sort-doing")
    await activateButton(panel, task, "fleet-sync")
    const finalNode = renderedNode(panel)

    // Assert
    assert.equal(findUiNode(node, "fleet-clear-filter")?.type, "button")
    assert.equal(sortLabel, "P")
    assert.equal(findUiNode(finalNode, "fleet-sort-flip-ready")?.props.text, "↓")
    assert.equal(findUiNode(finalNode, "fleet-sync")?.props.text, "Sync: off")
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "call"),
        false,
    )
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the view switch button toggles popup and side panel with notifications", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        dialog: { select: () => "priority" },
    })
    const { panel, task } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()

    // Act: side preference toggles to popup, then back to side.
    await activateButton(panel, task, "fleet-switch-view")
    const firstToast = fixture.toastCalls.at(-1)
    await activateButton(panel, task, "fleet-switch-view")
    const secondToast = fixture.toastCalls.at(-1)

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "open"),
        true,
    )
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "close"),
        true,
    )
    assert.deepEqual(fixture.layoutOpenCalls.at(-1), {
        panelId: "fleet",
        options: { sessionId: "ses_main", transition: "default" },
    })
    assert.equal(firstToast?.title, "Fleet board opens as a popup.")
    assert.equal(secondToast?.title, "Fleet board opens in the side panel.")
})

test("the Rules button loads project rules into the rendered panel", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            rules: {
                result: {
                    rules: [
                        {
                            id: "R-0001",
                            title: "Tests cover everything",
                            severity: "must",
                            kind: "requirement",
                            text: "100%",
                        },
                    ],
                },
            },
        }),
    })
    const { panel, task } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-rules")
    const node = renderedNode(panel)

    // Assert
    assert.equal(findUiNode(node, "fleet-rules-panel")?.type, "col")
    assert.equal(findUiNode(node, "fleet-rule-title-R-0001")?.text, "Tests cover everything")
    assert.equal(findUiNode(node, "fleet-rule-archive-R-0001")?.type, "button")
})

test("the popup dialog renderer shows the same board model for the Inbox fallback", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [] })
    const { task, dialog, command } = startPlugin(fixture)
    command("open").run()
    await task.runAll()
    const viewFixture = createFakeView()

    // Act
    const node = dialog.render(viewFixture.view, { data: { sessionId: "ses_main", directory: "/repo" } })

    // Assert
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(viewFixture.memos[0]?.key, "fleet-panel")
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-directory")?.text, "/repo")
})

test("a failing server response surfaces the board error and retry control", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin(createFailingRpcHostFixture())
    panel.onFocus?.(props)

    // Act
    await task.runAll()
    const node = renderedNode(panel)

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => call.method),
        ["ensure"],
    )
    assert.equal(findUiNode(node, "fleet-error-text")?.text, "server offline")
    assert.equal(findUiNode(node, "fleet-error-text")?.props.color, "status-danger")
    assert.equal(findUiNode(node, "fleet-retry")?.type, "button")
    assert.equal(findUiNode(node, "fleet-run")?.props.disabled, true)
})

test("a routed session change schedules and loads the new workspace", async () => {
    // Arrange
    const { fixture, task } = startPlugin()

    // Act
    fixture.emitRouted({ id: "ses_other", directory: "/other" })
    await task.runAll()

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            { method: "ensure", input: { root: "/other" }, directory: "/other" },
            { method: "loop", input: { root: "/other" }, directory: "/other" },
            {
                method: "call",
                input: { root: "/other", method: "board_tasks", params: {} },
                directory: "/other",
            },
            {
                method: "call",
                input: { root: "/other", method: "status", params: {} },
                directory: "/other",
            },
            { method: "loop", input: { root: "/other" }, directory: "/other" },
        ],
    )
    assert.equal(fixture.signalFires(), 4)
})

test("a cleared routed session schedules no refresh", () => {
    // Arrange
    const { fixture, task } = startPlugin()

    // Act
    fixture.emitRouted(null)

    // Assert
    assert.equal(task.queue.length, 0)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("a routed session without a directory schedules no refresh", () => {
    // Arrange
    const { fixture, task } = startPlugin()

    // Act
    fixture.emitRouted({ id: "ses_empty", directory: "" })

    // Assert
    assert.equal(task.queue.length, 0)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the view switch command schedules a popup-to-side or side-to-popup transition", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin(
        createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] }),
    )
    command("open").run()
    await task.runAll()

    // Act
    command("view").run()
    await task.runAll()

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "open"),
        true,
    )
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Fleet board opens as a popup.", variant: "default" })
})

test("the remaining palette commands dispatch their controller actions", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed })
    const { task, panel, command } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    for (const id of ["run", "pause", "resume", "context"]) {
        command(id).run()
        await task.runAll()
    }

    // Assert
    const methods = fixture.rpcCalls.map((call) => (call.method === "call" ? String(call.input.method) : call.method))
    assert.ok(methods.includes("tick"))
    assert.ok(methods.includes("pause"))
    assert.ok(methods.includes("resume"))
    assert.ok(methods.includes("context"))
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "alert"),
        true,
    )
    assert.ok(fixture.toastCalls.some((toast) => toast.variant === "success"))
})

test("panel controls cover rules CRUD, detail navigation, task/fleet actions, and loop tabs", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        dialog: {
            prompt(options) {
                switch (options.title) {
                    case "Filter tasks":
                        return "migrate"
                    case "Add task":
                        return "New task"
                    case "Acceptance criteria":
                        return "Ready"
                    case "New project rule":
                        return "Coverage"
                    case "Rule requirement":
                        return "Cover everything"
                    case "Scope globs":
                        return "plugin"
                    case "Optional check command":
                        return "npm test"
                    default:
                        return null
                }
            },
            select(options) {
                switch (options.title) {
                    case "Task actions":
                        return "T-0001"
                    case "Task T-0001":
                        return "retry"
                    case "Fleet actions":
                        return "loop"
                    case "Severity":
                        return "must"
                    case "Rule kind":
                        return "requirement"
                    default:
                        return null
                }
            },
            confirm() {
                return true
            },
            alert() {},
        },
        rpc: rpcWith({
            loop: { session: "ses_loop", parent: "ses_parent", running: true },
            board_tasks: { result: [sampleTask] },
            rules: {
                result: {
                    rules: [
                        {
                            id: "R-0001",
                            title: "Rule",
                            severity: "must",
                            kind: "requirement",
                            text: "Keep it tested",
                        },
                    ],
                },
            },
        }),
    })
    const { task, panel, dialog, command } = startPlugin(fixture)
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-search")
    await activateButton(panel, task, "fleet-clear-filter")
    await activateButton(panel, task, "fleet-rules")
    await activateButton(panel, task, "fleet-rules-refresh")
    await activateButton(panel, task, "fleet-rules-add")
    await activateButton(panel, task, "fleet-rule-archive-R-0001")
    await activateButton(panel, task, "fleet-rules-close")
    await activateButton(panel, task, "fleet-card-T-0001")
    await activateButton(panel, task, "fleet-detail-refresh")
    await activateButton(panel, task, "fleet-detail-back")
    await activateButton(panel, task, "fleet-detail-trail-0")
    await activateButton(panel, task, "fleet-task-actions")
    await activateButton(panel, task, "fleet-fleet-actions")
    await activateButton(panel, task, "fleet-open-loop")
    await activateButton(panel, task, "fleet-open-coordinator")
    await activateButton(panel, task, "fleet-detail-close")
    command("add").run()
    await task.runAll()
    const fallbackPanel = renderedNode(panel, createFakeView().view)
    const fallbackPanelNode = panel.render(createFakeView().view, { sessionId: "", directory: "" })
    const fallbackDialogNode = dialog.render(createFakeView().view, {})

    // Assert
    const methods = fixture.rpcCalls.map((call) => (call.method === "call" ? String(call.input.method) : call.method))
    assert.ok(methods.includes("rule_add"))
    assert.ok(methods.includes("rule_archive"))
    assert.ok(methods.includes("show"))
    assert.ok(methods.includes("retry"))
    assert.ok(methods.includes("add"))
    assert.equal(
        fixture.tabOpenCalls.some((call) => call.sessionId === "ses_loop"),
        true,
    )
    assert.equal(
        fixture.tabOpenCalls.some((call) => call.sessionId === "ses_parent"),
        true,
    )
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "confirm" && call.options?.title === "Archive R-0001?"),
        true,
    )
    assert.equal(findUiNode(fallbackPanel, "fleet-directory")?.text, "/repo")
    assert.equal(findUiNode(fallbackPanelNode, "fleet-directory")?.text, "/repo")
    assert.equal(findUiNode(fallbackDialogNode, "fleet-directory")?.text, "/repo")
})

test("the host adapter exposes owned dialog, toast, layout, tab, and board render ports", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        narrow: true,
        tabs: [{ sessionId: "ses_main" }],
        routed,
    })
    const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))
    const host = hostModule.createPsychoscriptHost(fixture.ctx, createFakeUi(), createFakeTask().task)

    // Act
    const routedSession = host.routedSession()
    const availability = host.availability("ses_main")
    await host.dialogs.prompt({ title: "Prompt", placeholder: "Type" })
    await host.dialogs.select({ title: "Select", options: [{ value: "a", label: "A" }], value: "a" })
    await host.dialogs.confirm({ title: "Confirm", body: "Body", confirmLabel: "Yes", destructive: true })
    await host.dialogs.alert({ title: "Alert", body: "Body" })
    host.notify("Saved", "success")
    host.openSide({ sessionId: "ses_main", directory: "/repo" })
    host.openPopup({ sessionId: "ses_main", directory: "/repo" })
    host.closePopup()
    host.openSession("ses_main")
    const rendered = host.renderBoard(
        createFakeView().view,
        {
            version: "1:1",
            placement: "side",
            compact: false,
            directory: "/repo",
            sessionId: "ses_main",
            phase: "ready",
            missing: false,
            loaded: true,
            refreshing: false,
            busy: false,
            canAct: true,
            paused: false,
            filter: "",
            filterActive: false,
            sync: true,
            syncLabel: "Sync: on",
            viewMode: "side",
            viewLabel: "Popup",
            counts: "",
            load: "",
            tick: "",
            loadingText: "loading…",
            error: "",
            notice: "",
            hasLoop: false,
            coordinator: "",
            coordinatorLabel: "Open coordinator",
            columns: [],
            detail: null,
            rules: null,
        },
        {
            refresh() {},
            tick() {},
            pause() {},
            resume() {},
            add() {},
            search() {},
            clearFilter() {},
            toggleSync() {},
            chooseSort() {},
            flipSort() {},
            switchView() {},
            openTask() {},
            taskActions() {},
            fleetActions() {},
            openRules() {},
            closeRules() {},
            refreshRules() {},
            addRule() {},
            archiveRule() {},
            closeDetail() {},
            refreshDetail() {},
            backDetail() {},
            jumpDetail() {},
            openLoop() {},
            openCoordinator() {},
        },
    )

    // Assert
    assert.deepEqual(routedSession, routed)
    assert.deepEqual(availability, { narrow: true, hasShellTab: true })
    assert.deepEqual(
        fixture.dialogCalls.map((call) => call.kind),
        ["prompt", "select", "confirm", "alert", "open", "close"],
    )
    assert.deepEqual(fixture.toastCalls, [{ title: "Saved", variant: "success" }])
    assert.deepEqual(fixture.layoutOpenCalls, [
        { panelId: "fleet", options: { sessionId: "ses_main", transition: "default" } },
    ])
    assert.deepEqual(fixture.tabOpenCalls, [{ sessionId: "ses_main", focus: true }])
    assert.equal(rendered?.props.key, "fleet-panel")
})

test("the host adapter maps an RPC response without json or error fields", () => {
    // Arrange
    const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))
    const response = { ok: true, status: 204, text: "" }

    // Act
    const mapped = hostModule.mapResponse(response)

    // Assert
    assert.deepEqual(mapped, { ok: true, status: 204, json: null, text: "", error: "" })
})
