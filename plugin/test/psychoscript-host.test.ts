import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { createRequire } from "node:module"
import { dirname, join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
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
    type BoardModel,
    type BoardModelModule,
    type BoardNotifyVariant,
    type BoardTask,
    type BoardViewHandlers,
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

// Boundary kind (R-0003): contract tests for the host adapter and composition
// root against the pinned Psychoscript host fixture. The real @opencode/ui and
// Psychoscript window host exist only inside OpenCode Desktop, so this suite
// checks the documented host contract (registration, layout routing, RPC
// request shape, host adapter ports, and failure doubles) rather than launching
// a real Desktop host. Controller and view semantics are covered separately by
// collaboration tests through owned ports and the @opencode/ui contract suite.

type WindowHalf = {
    kind: "window"
    setup(ctx: PsychoscriptHostContext): void
}

// Resolve the entry the Desktop host loads: package export ./gui-experimental
// points at plugin.toml, whose entry names the shipped GUI module.
function packageExportEntryPath(): string {
    const pluginRoot = fileURLToPath(new URL("../", import.meta.url))
    const requireFromPlugin = createRequire(join(pluginRoot, "package.json"))
    const manifestPath = requireFromPlugin.resolve("oc-fleet/gui-experimental")
    const manifest = readFileSync(manifestPath, "utf8")
    const entry = /^entry\s*=\s*"([^"]+)"$/m.exec(manifest)?.[1]
    if (!entry) throw new Error("plugin.toml does not declare an entry")
    return join(dirname(manifestPath), entry)
}

// The installed Psychoscript VM exposes bare globals declared by the host
// contract (`task`) and has no Node `globalThis`. Match that scope by passing
// `task` as the only bare global and shadowing `globalThis` with undefined.
function loadWindowHalf(task: FakeTask["task"]): WindowHalf {
    return loadPsychoscript<WindowHalf>(packageExportEntryPath(), {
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

type DialogSelectAnswer = string | null | undefined | Promise<string | null | undefined>

function dialogSelecting(
    action: string,
    fallback?: (options: Record<string, unknown>) => DialogSelectAnswer,
): (options: Record<string, unknown>) => DialogSelectAnswer {
    return (options: Record<string, unknown>) => {
        if (options.title === "Fleet actions") return action
        return fallback ? fallback(options) : null
    }
}

function startPlugin(
    fixture: PsychoscriptHostFixture = createPsychoscriptHostFixture(),
    taskFixture: FakeTask = createFakeTask(),
): {
    fixture: PsychoscriptHostFixture
    task: FakeTask
    panel: PsychoscriptPanelSpec
    dialog: PsychoscriptDialogSpec
    detailDialog: PsychoscriptDialogSpec
    textDialog: PsychoscriptDialogSpec
    commands: PsychoscriptCommandSpec[]
    command(id: string): PsychoscriptCommandSpec
} {
    loadWindowHalf(taskFixture.task).setup(fixture.ctx)
    const panel = fixture.panels[0]
    const dialog = fixture.dialogs.find((entry) => entry.id === "board")
    const detailDialog = fixture.dialogs.find((entry) => entry.id === "task")
    const textDialog = fixture.dialogs.find((entry) => entry.id === "text")
    if (!panel || !dialog || !detailDialog || !textDialog) {
        throw new Error("plugin did not register its panel and dialogs")
    }
    return {
        fixture,
        task: taskFixture,
        panel,
        dialog,
        detailDialog,
        textDialog,
        commands: fixture.commands,
        command(id) {
            const found = fixture.commands.find((entry) => entry.id === id)
            if (!found) throw new Error(`missing command: ${id}`)
            return found
        },
    }
}

const props: PsychoscriptPanelProps = {
    sessionId: "ses_main",
    directory: "/repo",
    active: true,
    placement: "side",
    width: 623,
    height: 800,
}
const routed: { id: string; directory: string } = { id: "ses_main", directory: "/repo" }
const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))
const boardModelModule = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))

async function startedPlugin(
    fixture: PsychoscriptHostFixture = createPsychoscriptHostFixture(),
    taskFixture: FakeTask = createFakeTask(),
): Promise<ReturnType<typeof startPlugin>> {
    const plugin = startPlugin(fixture, taskFixture)
    plugin.panel.onFocus?.(props)
    await taskFixture.runAll()
    return plugin
}

function renderedNode(
    panel: PsychoscriptPanelSpec,
    view: FakeView = createFakeView().view,
    renderProps: PsychoscriptPanelProps = props,
): FakeUiNode {
    const node = panel.render(view, renderProps)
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

async function pressNodeButton(node: FakeUiNode, key: string, task: FakeTask): Promise<void> {
    const button = findUiNode(node, key)
    const onPress = button?.props.onPress
    if (typeof onPress !== "function") throw new Error(`missing button handler: ${key}`)
    onPress()
    await task.runAll()
}

async function activateDialogButton(
    dialog: PsychoscriptDialogSpec,
    task: FakeTask,
    key: string,
    data: { sessionId: string; directory: string },
    view: FakeView = createFakeView().view,
): Promise<void> {
    const node = dialog.render(view, { data })
    if (!node) throw new Error("dialog render returned no node")
    const button = findUiNode(node, key)
    const onPress = button?.props.onPress
    if (typeof onPress !== "function") throw new Error(`missing dialog button handler: ${key}`)
    onPress()
    await task.runAll()
}

async function activateDetailButton(
    detailDialog: PsychoscriptDialogSpec,
    task: FakeTask,
    key: string,
    view: FakeView = createFakeView().view,
): Promise<void> {
    const node = detailDialog.render(view, { data: { sessionId: "ses_main", directory: "/repo" } })
    if (!node) throw new Error("task detail render returned no node")
    const button = findUiNode(node, key)
    const onPress = button?.props.onPress
    if (typeof onPress !== "function") throw new Error(`missing detail button handler: ${key}`)
    onPress()
    await task.runAll()
}

async function runCommand(command: PsychoscriptCommandSpec, task: FakeTask): Promise<void> {
    command.run()
    await task.runAll()
}

async function waitForDialogOpen(fixture: PsychoscriptHostFixture, id: string): Promise<void> {
    const deadline = Date.now() + 1000
    while (Date.now() < deadline) {
        if (fixture.dialogCalls.some((call) => call.kind === "open" && call.id === id)) return
        await new Promise((resolve) => setTimeout(resolve, 0))
    }
    throw new Error(`dialog did not open: ${id}`)
}

function textCloseHandler(fixture: PsychoscriptHostFixture): () => void {
    const textDialog = fixture.dialogs.find((entry) => entry.id === "text")
    if (!textDialog) throw new Error("plugin did not register the text dialog")
    const node = textDialog.render(createFakeView().view, { data: { title: "Context", body: "long text" } })
    const close = node ? findUiNode(node, "fleet-text-close")?.props.onPress : undefined
    if (typeof close !== "function") throw new Error("missing text close handler")
    return () => {
        close()
    }
}

async function emitRoutedSession(
    fixture: PsychoscriptHostFixture,
    task: FakeTask,
    session: { id: string; directory: string } | null,
): Promise<void> {
    fixture.emitRouted(session)
    await task.runAll()
}

function rpcMethods(fixture: PsychoscriptHostFixture): string[] {
    return fixture.rpcCalls.map((call) => (call.method === "call" ? String(call.input.method) : call.method))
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
        checks_state: "success",
        review_state: "fleet_approved",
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

const attachmentTask: BoardTask = {
    ...sampleTask,
    attachments: [
        {
            id: "att1",
            display_name: "notes.txt",
            media_type: "text/plain",
            byte_size: 2048,
            storage_path: ".fleet/attachments/notes.txt",
            sha256: "abc123",
        },
    ],
}

test("the plugin registers one panel, one dialog, and palette commands for every session layout", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const task = createFakeTask()

    // Act
    const { panel, dialog, detailDialog, textDialog, commands, command } = startPlugin(fixture, task)

    // Assert
    assert.equal(fixture.panels.length, 1)
    assert.equal(fixture.dialogs.length, 3)
    assert.equal(commands.length, 7)
    assert.equal(fixture.contributions.length, 11)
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
        { id: detailDialog.id, title: detailDialog.title, size: detailDialog.size },
        { id: "task", title: "Task details", size: "x-large" },
    )
    assert.deepEqual(
        { id: textDialog.id, title: textDialog.title, size: textDialog.size },
        { id: "text", title: "Fleet details", size: "x-large" },
    )
    assert.equal(typeof dialog.onDismiss, "function")
    assert.equal(typeof detailDialog.onDismiss, "function")
    assert.equal(typeof textDialog.onDismiss, "function")
    assert.equal(hostModule.TASK_DIALOG_ID, "task")
    assert.equal(hostModule.TEXT_DIALOG_ID, "text")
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

test("the palette command toggles the Fleet panel when no session is routed", () => {
    // Arrange: the fixture starts with no routed session.
    const { fixture, task, command } = startPlugin()

    // Act
    command("open").run()

    // Assert
    assert.deepEqual(fixture.layoutCalls, [{ panelId: "fleet", options: { transition: "default" } }])
    assert.equal(fixture.rpcCalls.length, 0)
    assert.equal(task.queue.length, 0)
})

test("the context palette command uses the workspace label", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const task = createFakeTask()

    // Act
    const { command } = startPlugin(fixture, task)

    // Assert
    assert.equal(command("context").title, "Fleet: Workspace context")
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
    await runCommand(command("open"), task)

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

test("a routed session without a shell tab falls back to the layout-independent popup", async () => {
    // Arrange: routed session exists but the layout has no session tab.
    const { fixture, task, command } = startPlugin(createPsychoscriptHostFixture({ routed, narrow: false, tabs: [] }))

    // Act
    await runCommand(command("open"), task)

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
    await runCommand(command("open"), task)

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
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0:623" }])
    assert.equal(node.type, "col")
    assert.equal(node.props.key, "fleet-panel")
    assert.equal(node.props.pad, 16)
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-loop")?.props.text, "○ No Fleet loop")
    assert.equal(findUiNode(node, "fleet-refresh")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-add")?.props.disabled, true)
    assert.equal(findUiNode(node, "fleet-loading-title")?.text, "Loading")
    assert.equal(findUiNode(node, "fleet-loading-text")?.text, "Loading board…")
})

test("a mobile panel render uses compact spacing", () => {
    // Arrange
    const { panel } = startPlugin()
    const mobileProps: PsychoscriptPanelProps = { ...props, placement: "mobile" }

    // Act
    const node = panel.render(createFakeView().view, mobileProps)

    // Assert
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(node?.props.pad, 12)
})

test("a mobile panel render passes touch targets into the board memo and controls", () => {
    // Arrange
    const { panel } = startPlugin()
    const viewFixture = createFakeView()
    const mobileProps: PsychoscriptPanelProps = { ...props, placement: "mobile" }

    // Act
    const node = panel.render(viewFixture.view, mobileProps)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0:623:touch" }])
    for (const key of ["fleet-refresh", "fleet-filter", "fleet-sort", "fleet-view-list"]) {
        assert.equal(findUiNode(node, key)?.props.minH, 44, key)
    }
})

test("a mobile panel render passes touch targets to the board popup dialog", () => {
    // Arrange
    const { panel, dialog } = startPlugin()
    panel.render(createFakeView().view, { ...props, placement: "mobile" })
    const viewFixture = createFakeView()

    // Act
    const node = dialog.render(viewFixture.view, { data: {} })

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0:touch" }])
    assert.equal(findUiNode(node, "fleet-refresh")?.props.minH, 44)
    assert.equal(findUiNode(node, "fleet-filter")?.props.minH, 44)
})

test("a mobile panel render passes touch targets to the text dialog", () => {
    // Arrange
    const { panel, textDialog } = startPlugin()
    panel.render(createFakeView().view, { ...props, placement: "mobile" })
    const viewFixture = createFakeView()

    // Act
    const node = textDialog.render(viewFixture.view, { data: { title: "Context", body: "one\ntwo" } })

    // Assert
    assert.equal(findUiNode(node, "fleet-text-close")?.props.minH, 44)
})

test("a desktop panel render clears touch targets for dialogs", () => {
    // Arrange
    const { panel, textDialog } = startPlugin()
    panel.render(createFakeView().view, { ...props, placement: "mobile" })
    panel.render(createFakeView().view, props)
    const viewFixture = createFakeView()

    // Act
    const node = textDialog.render(viewFixture.view, { data: { title: "Context", body: "one\ntwo" } })

    // Assert
    assert.equal(findUiNode(node, "fleet-text-close")?.props.minH, 40)
})

test("a panel render passes its supported width into the list layout", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { panel } = await startedPlugin(fixture)
    const viewFixture = createFakeView()

    // Act
    const node = panel.render(viewFixture.view, props)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "4:4:623" }])
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(node?.props.minW, 0)
    assert.equal(node?.props.shrink, true)
    assert.equal(node?.props.clip, true)
    assert.ok(findUiNode(node, "fleet-list"))
    assert.ok(findUiNode(node, "fleet-card-T-0001"))
    assert.equal(findUiNode(node, "fleet-columns"), undefined)
    assert.equal(findUiNode(node, "fleet-lanes")?.props.scrollX, true)
    assert.equal(findUiNode(node, "fleet-lanes")?.props.shrink, false)
    assert.equal(findUiNode(node, "fleet-add")?.props.text, "Add task")
})

test("a narrow panel render keeps a compact horizontal lane strip", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { panel } = await startedPlugin(fixture)
    const viewFixture = createFakeView()
    const narrowProps: PsychoscriptPanelProps = { ...props, width: 360 }

    // Act
    const node = panel.render(viewFixture.view, narrowProps)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "4:4:360" }])
    assert.equal(node?.props.pad, 12)
    assert.equal(findUiNode(node, "fleet-lanes")?.props.wrap, false)
    assert.equal(findUiNode(node, "fleet-lanes")?.props.scrollX, true)
    assert.ok(findUiNode(node, "fleet-list"))
    assert.equal(findUiNode(node, "fleet-load")?.props.text, "0/1")
    assert.equal(findUiNode(node, "fleet-add")?.props.text, "+")
})

test("a panel render falls back to the last focused session directory when props are empty", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed })
    const { task, panel } = startPlugin(fixture)
    await emitRoutedSession(fixture, task, routed)

    // Act
    const node = panel.render(createFakeView().view, { ...props, sessionId: "", directory: "" })

    // Assert
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-missing"), undefined)
    assert.ok(findUiNode(node, "fleet-lanes"))
})

test("focusing the panel schedules a refresh task and a low-frequency background timer", () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()

    // Act
    panel.onFocus?.(props)

    // Assert
    assert.equal(task.queue.length, 1)
    assert.equal(fixture.rpcCalls.length, 0)
    assert.deepEqual(
        task.delays.map((delay) => delay.seconds),
        [5],
    )
})

test("dialog rendering reuses the background timer scheduled on focus", () => {
    // Arrange
    const { panel, dialog, task } = startPlugin()
    panel.onFocus?.(props)

    // Act
    dialog.render(createFakeView().view, { data: { sessionId: props.sessionId, directory: props.directory } })

    // Assert
    assert.equal(task.delays.length, 1)
    assert.equal(task.delays[0]?.seconds, 5)
})

test("dialog rendering schedules the background timer when the panel has not been focused", () => {
    // Arrange
    const { dialog, task } = startPlugin()

    // Act
    dialog.render(createFakeView().view, { data: { sessionId: props.sessionId, directory: props.directory } })

    // Assert
    assert.equal(task.delays.length, 1)
    assert.equal(task.delays[0]?.seconds, 5)
})

test("task detail dialog rendering schedules the background timer when the panel has not been focused", () => {
    // Arrange
    const { detailDialog, task } = startPlugin()

    // Act
    detailDialog.render(createFakeView().view, { data: { sessionId: props.sessionId, directory: props.directory } })

    // Assert
    assert.equal(task.delays.length, 1)
    assert.equal(task.delays[0]?.seconds, 5)
})

test("dismissing the task detail dialog clears the open detail state", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    const viewFixture = createFakeView()
    detailDialog.render(viewFixture.view, { data: { sessionId: "ses_main", directory: "/repo" } })

    // Act
    detailDialog.onDismiss?.()
    await task.runAll()

    // Assert
    assert.equal(
        detailDialog.render(createFakeView().view, { data: { sessionId: "ses_main", directory: "/repo" } }),
        null,
    )
})

test("a dismissed task detail is not reopened when the next long text page closes", async () => {
    // Arrange
    const longText = Array.from({ length: 40 }, (_, index) => `line ${index}`).join("\n")
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({
            board_tasks: { result: [sampleTask] },
            context: { result: { text: longText } },
        }),
    })
    const { task, panel, detailDialog, command } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    if (typeof detailDialog.onDismiss !== "function") throw new Error("task detail has no dismissal handler")
    detailDialog.onDismiss()
    await task.runAll()
    fixture.dialogCalls.length = 0
    const contextRun = runCommand(command("context"), task)
    await waitForDialogOpen(fixture, "text")
    const close = textCloseHandler(fixture)

    // Act
    close()
    await contextRun

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => (call.kind === "open" ? `open:${call.id}` : call.kind)),
        ["open:text", "close"],
    )
})

test("a dismissed board popup is not reopened when the next long text page closes", async () => {
    // Arrange
    const longText = Array.from({ length: 40 }, (_, index) => `line ${index}`).join("\n")
    const fixture = createPsychoscriptHostFixture({
        routed,
        narrow: true,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({ context: { result: { text: longText } } }),
    })
    const { task, dialog, command } = await startedPlugin(fixture)
    await runCommand(command("open"), task)
    if (typeof dialog.onDismiss !== "function") throw new Error("board popup has no dismissal handler")
    dialog.onDismiss()
    fixture.dialogCalls.length = 0
    const contextRun = runCommand(command("context"), task)
    await waitForDialogOpen(fixture, "text")
    const close = textCloseHandler(fixture)

    // Act
    close()
    await contextRun

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => (call.kind === "open" ? `open:${call.id}` : call.kind)),
        ["open:text", "close"],
    )
})

test("the registered text dialog restores the dialog it replaced when the host dismisses it", async () => {
    // Arrange
    const longText = Array.from({ length: 40 }, (_, index) => `line ${index}`).join("\n")
    const fixture = createPsychoscriptHostFixture({
        routed,
        narrow: true,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({ context: { result: { text: longText } } }),
    })
    const { task, command, textDialog } = await startedPlugin(fixture)
    await runCommand(command("open"), task)
    if (typeof textDialog.onDismiss !== "function") throw new Error("text dialog has no dismissal handler")
    fixture.dialogCalls.length = 0
    const contextRun = runCommand(command("context"), task)
    await waitForDialogOpen(fixture, "text")

    // Act
    textDialog.onDismiss()
    await contextRun

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.map((call) => (call.kind === "open" ? `open:${call.id}` : call.kind)),
        ["open:text", "open:board"],
    )
})

test("window disposal clears the background refresh timer", () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)

    // Act
    fixture.emitDisposing()

    // Assert
    assert.equal(task.delays[0]?.cancelled, true)
})

test("the background timer reloads board state through query ports without ensure", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] })
    const { task } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    const background = task.delays.findIndex((delay) => delay.seconds === 5 && !delay.cancelled)
    task.fireDelay(background)

    // Act
    await task.runAll()

    // Assert
    const methods = rpcMethods(fixture)
    assert.equal(methods.includes("ensure"), false)
    assert.equal(methods.includes("board_tasks"), true)
    assert.equal(methods.includes("status"), true)
    assert.equal(methods.includes("loop"), true)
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

test("the panel refresh button schedules a workspace refresh through the host boundary", async () => {
    // Arrange
    const { fixture, task, panel } = await startedPlugin()
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-refresh")

    // Assert
    assert.equal(fixture.rpcCalls[0]?.method, "ensure")
    assert.equal(rpcMethods(fixture).includes("board_tasks"), true)
})

test("the panel Run tick button sends a forced tick parented to the focused session", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            status: {
                result: {
                    paused: false,
                    needs_tick: true,
                    reasons: ["dirty"],
                    counts: { ready: 1, doing: 0, review: 0, blocked: 0, done: 0 },
                    wip: { load: 0, max_load: 4, mode: "auto" },
                    capacity: { reason: "ok" },
                },
            },
        }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-run")

    // Assert
    assert.deepEqual(fixture.rpcCalls[0], {
        rpcId: "oc-fleet",
        method: "tick",
        input: { root: "/repo", force: true, parent: "ses_main" },
        options: { directory: "/repo" },
    })
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "tick started", variant: "success" })
    assert.equal(rpcMethods(fixture).includes("board_tasks"), true)
})

test("the panel Run tick button toasts a warning when the tick does not start", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            status: {
                result: {
                    paused: false,
                    needs_tick: true,
                    reasons: ["dirty"],
                    counts: { ready: 1, doing: 0, review: 0, blocked: 0, done: 0 },
                    wip: { load: 0, max_load: 4, mode: "auto" },
                    capacity: { reason: "ok" },
                },
            },
            tick: { started: false, reason: "a fleet tick is already running" },
        }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-run")

    // Assert
    assert.deepEqual(fixture.rpcCalls[0]?.input, { root: "/repo", force: true, parent: "ses_main" })
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "a fleet tick is already running",
        variant: "default",
        icon: "warning",
    })
})

test("the panel Run tick button toasts a generic warning when no reason is returned", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            status: {
                result: {
                    paused: false,
                    needs_tick: true,
                    reasons: ["dirty"],
                    counts: { ready: 1, doing: 0, review: 0, blocked: 0, done: 0 },
                    wip: { load: 0, max_load: 4, mode: "auto" },
                    capacity: { reason: "ok" },
                },
            },
            tick: { started: false },
        }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-run")

    // Assert
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "tick was not started",
        variant: "default",
        icon: "warning",
    })
})

test("the Fleet loop menu offers canonical Fleet loop actions", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ dialog: { select: () => null } })
    const { task, panel } = await startedPlugin(fixture)
    fixture.dialogCalls.length = 0
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-loop")

    // Assert
    const select = fixture.dialogCalls.find((call) => call.kind === "select")
    assert.equal(select?.options?.title, "Fleet loop")
    assert.deepEqual((select?.options as { options?: unknown } | undefined)?.options, [
        { value: "tick", label: "Run tick" },
        { value: "pause", label: "Pause Fleet loop" },
        { value: "restart", label: "Restart Fleet loop…" },
        { value: "open", label: "Open Fleet loop" },
    ])
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the Fleet loop menu Pause item sends a pause command and toasts success", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: { select: dialogSelecting("pause", (options) => (options.title === "Fleet loop" ? "pause" : null)) },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-loop")

    // Assert
    assert.equal(rpcMethods(fixture).includes("pause"), true)
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Auto ticks paused.", variant: "success" })
})

test("the panel Resume button sends a resume command and toasts success", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            status: {
                result: {
                    paused: true,
                    needs_tick: false,
                    reasons: [],
                    counts: { ready: 0, doing: 0, review: 0, blocked: 0, done: 0 },
                    wip: { load: 0, max_load: 1, mode: "auto" },
                    capacity: { reason: "ok" },
                },
            },
        }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-pause")

    // Assert
    assert.equal(rpcMethods(fixture).includes("resume"), true)
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "resume").map((call) => call.input),
        [{ root: "/repo" }],
    )
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Auto ticks resumed.", variant: "success" })
})

test("the panel Resume button toasts a warning while a scheduled pause still holds", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            status: {
                result: {
                    paused: true,
                    needs_tick: false,
                    reasons: [],
                    counts: { ready: 0, doing: 0, review: 0, blocked: 0, done: 0 },
                    wip: { load: 0, max_load: 1, mode: "auto" },
                    capacity: { reason: "ok" },
                },
            },
            resume: { paused: true, paused_reason: "peak hours 01:00-04:00 UTC" },
        }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-pause")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "resume").map((call) => call.input),
        [{ root: "/repo" }],
    )
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "Manual pause cleared. Auto ticks remain paused: peak hours 01:00-04:00 UTC",
        variant: "default",
        icon: "warning",
    })
})

test("the Add task button prompts and dispatches the add command through the host boundary", async () => {
    // Arrange
    const answers = ["New task", "Done when tests pass"]
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            prompt() {
                return answers.shift() ?? null
            },
        },
    })
    const { task, panel } = await startedPlugin(fixture)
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
})

test("the filter button prompts for a filter without sending a write request", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            prompt() {
                return "migrate"
            },
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-search")

    // Assert
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "prompt").length, 1)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the clear filter button updates the in-process projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            prompt() {
                return "worker"
            },
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-search")
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateButton(panel, task, "fleet-clear-filter")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the sort menu opens and applies a sort choice without sending a write request", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            select() {
                return "priority"
            },
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-sort")

    // Assert
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "select").length, 1)
    assert.equal(fixture.rpcCalls.length, 0)
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-sort")?.props.text, "Priority")
})

test("the sort menu reverse action updates the in-process projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: { select: () => "reverse" },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateButton(panel, task, "fleet-sort")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the sort menu link action updates the in-process projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        dialog: { select: () => "link" },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateButton(panel, task, "fleet-sort")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the per-column sort dialog applies a column sort without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
        dialog: { select: () => "priority" },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-sort-ready")

    // Assert
    assert.equal(
        fixture.dialogCalls
            .filter((call) => call.kind === "select")
            .map((call) => call.options?.title)
            .join(","),
        "Sort Ready",
    )
    assert.equal(fixture.rpcCalls.length, 0)
    assert.equal(findUiNode(renderedNode(panel), "fleet-sort-ready")?.props.text, "Priority")
})

test("the per-column sort direction flip updates the projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    const before = findUiNode(renderedNode(panel), "fleet-sort-flip-ready")?.props.text

    // Act
    await activateButton(panel, task, "fleet-sort-flip-ready")

    // Assert
    assert.notEqual(findUiNode(renderedNode(panel), "fleet-sort-flip-ready")?.props.text, before)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the per-column tag prompt filters that column without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [{ ...sampleTask, tags: ["core", "ui"] }] } }),
        dialog: { prompt: () => "core" },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-tag-ready")

    // Assert
    const prompts = fixture.dialogCalls.filter((call) => call.kind === "prompt")
    assert.equal(prompts.length, 1)
    assert.equal(prompts[0]?.options?.title, "Filter Ready by tags")
    assert.equal(fixture.rpcCalls.length, 0)
    assert.equal(findUiNode(renderedNode(panel), "fleet-tag-ready")?.props.text, "#1")
})

test("the view switch button opens the popup from the side panel, loads the board, and toasts", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0
    fixture.toastCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-switch-view")

    // Assert
    assert.deepEqual(
        fixture.dialogCalls.filter((call) => call.kind === "open"),
        [{ kind: "open", id: "board", data: { sessionId: "ses_main", directory: "/repo" } }],
    )
    assert.equal(rpcMethods(fixture).includes("ensure"), true)
    assert.equal(rpcMethods(fixture).includes("board_tasks"), true)
    assert.equal(rpcMethods(fixture).includes("status"), true)
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Fleet board opens as a popup.", variant: "default" })
})

test("a forced popup layout disables the view switch and avoids a dead-end toast", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        narrow: true,
    })
    const { task, panel } = await startedPlugin(fixture)
    const node = renderedNode(panel)
    const button = findUiNode(node, "fleet-switch-view")
    fixture.dialogCalls.length = 0
    fixture.toastCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-switch-view")

    // Assert
    assert.equal(button?.props.text, "Popup only")
    assert.equal(button?.props.disabled, true)
    assert.deepEqual(fixture.toastCalls, [])
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "open" && call.id === "board"),
        true,
    )
})

test("the Rules action in Fleet actions loads project rules through the query boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ dialog: { select: dialogSelecting("open_rules") } })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    assert.equal(rpcMethods(fixture).at(-1), "rules")
})

test("the rules refresh button reloads rules through the query boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ dialog: { select: dialogSelecting("open_rules") } })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-rules-refresh")

    // Assert
    assert.equal(rpcMethods(fixture).at(-1), "rules")
})

test("the rules close button updates the in-process projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ dialog: { select: dialogSelecting("open_rules") } })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateButton(panel, task, "fleet-rules-close")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
})

const glossaryTerms = [
    { term: "workspace", definition: "Shared root.", aliases: ["working directory"] },
    { term: "agent", definition: "Prompt file." },
    { term: "retired", definition: "Old meaning.", aliases: ["old"], status: "archived" },
]

function glossaryRpc(): HostFixtureOptions["rpc"] {
    return rpcWith({ glossary: { result: { terms: glossaryTerms } } })
}

test("Fleet actions appends Open glossary after the existing actions", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ dialog: { select: () => null } })
    const { task, panel } = await startedPlugin(fixture)
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    const select = fixture.dialogCalls.find((call) => call.kind === "select")
    assert.equal(select?.options?.title, "Fleet actions")
    assert.deepEqual((select?.options as { options?: unknown } | undefined)?.options, [
        { value: "context", label: "Workspace context" },
        { value: "loop", label: "Open Fleet loop" },
        { value: "orchestrator", label: "Orchestrator" },
        { value: "task", label: "Task actions" },
        { value: "open_rules", label: "Open rules panel" },
        { value: "rules", label: "Project rules" },
        { value: "maintenance", label: "Maintenance" },
        { value: "sync", label: "Board sync" },
        { value: "open_glossary", label: "Open glossary" },
    ])
})

test("the Open glossary action renders terms in the side panel layout through query ports only", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: glossaryRpc(),
        dialog: { select: dialogSelecting("open_glossary") },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-glossary-panel")?.type, "col")
    assert.equal(findUiNode(node, "fleet-glossary-title")?.text, "Project glossary")
    assert.equal(findUiNode(node, "fleet-glossary-term-0-term")?.text, "agent")
    assert.equal(findUiNode(node, "fleet-glossary-term-1-term")?.text, "workspace")
    assert.equal(findUiNode(node, "fleet-glossary-term-1-avoid")?.text, "avoid: working directory")
    assert.equal(findUiNode(node, "fleet-glossary-term-2"), undefined)
    assert.equal(findUiNode(node, "fleet-columns"), undefined)
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            {
                method: "call",
                input: { root: "/repo", method: "glossary", params: {} },
                directory: "/repo",
            },
        ],
    )
})

test("the Open glossary action renders terms in the popup dialog layout through query ports only", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [],
        rpc: glossaryRpc(),
        dialog: { select: dialogSelecting("open_glossary") },
    })
    const { task, dialog, command } = startPlugin(fixture)
    await runCommand(command("open"), task)
    fixture.rpcCalls.length = 0
    const data = { sessionId: "ses_main", directory: "/repo" }
    const before = dialog.render(createFakeView().view, { data })
    if (!before) throw new Error("board dialog render returned no node")

    // Act
    await pressNodeButton(before, "fleet-fleet-actions", task)

    // Assert
    const after = dialog.render(createFakeView().view, { data })
    if (!after) throw new Error("board dialog render returned no node")
    assert.equal(findUiNode(after, "fleet-glossary-panel")?.type, "col")
    assert.equal(findUiNode(after, "fleet-glossary-title")?.text, "Project glossary")
    assert.equal(findUiNode(after, "fleet-glossary-term-0-term")?.text, "agent")
    assert.equal(findUiNode(after, "fleet-glossary-term-1-avoid")?.text, "avoid: working directory")
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            {
                method: "call",
                input: { root: "/repo", method: "glossary", params: {} },
                directory: "/repo",
            },
        ],
    )
})

test("the Open glossary action renders terms in the narrow mobile layout through query ports only", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: glossaryRpc(),
        dialog: { select: dialogSelecting("open_glossary") },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    const mobileProps: PsychoscriptPanelProps = { ...props, placement: "mobile", width: 360 }

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    const node = renderedNode(panel, createFakeView().view, mobileProps)
    assert.equal(findUiNode(node, "fleet-glossary-panel")?.type, "col")
    assert.equal(findUiNode(node, "fleet-glossary-title")?.text, "Project glossary")
    assert.equal(findUiNode(node, "fleet-glossary-term-0-term")?.text, "agent")
    assert.equal(findUiNode(node, "fleet-columns"), undefined)
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
            directory: call.options?.directory,
        })),
        [
            {
                method: "call",
                input: { root: "/repo", method: "glossary", params: {} },
                directory: "/repo",
            },
        ],
    )
})

test("the glossary refresh button reloads glossary through the query boundary only", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: glossaryRpc(),
        dialog: { select: dialogSelecting("open_glossary") },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-glossary-refresh")

    // Assert
    assert.equal(findUiNode(renderedNode(panel), "fleet-glossary-panel")?.type, "col")
    assert.deepEqual(
        fixture.rpcCalls.map((call) => ({
            method: call.method,
            input: call.input,
        })),
        [{ method: "call", input: { root: "/repo", method: "glossary", params: {} } }],
    )
})

test("the glossary close button updates the in-process projection without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: glossaryRpc(),
        dialog: { select: dialogSelecting("open_glossary") },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateButton(panel, task, "fleet-glossary-close")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
    assert.equal(findUiNode(renderedNode(panel), "fleet-glossary-panel"), undefined)
})

test("the add rule button prompts and dispatches rule_add through the command boundary", async () => {
    // Arrange
    const prompts = ["Rule title", "Rule text", "src/**", "npm test"]
    const selects = ["must", "requirement"]
    const fixture = createPsychoscriptHostFixture({
        dialog: {
            prompt() {
                return prompts.shift() ?? null
            },
            select: dialogSelecting("open_rules", () => selects.shift() ?? null),
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-rules-add")

    // Assert
    assert.equal(rpcMethods(fixture).includes("rule_add"), true)
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "prompt").length, 4)
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "select").length, 2)
})

test("the archive rule button confirms and dispatches rule_archive through the command boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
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
        dialog: { confirm: () => true, select: dialogSelecting("open_rules") },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-rule-archive-R-0001")

    // Assert
    assert.equal(rpcMethods(fixture).includes("rule_archive"), true)
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "confirm" && call.options?.title === "Archive R-0001?"),
        true,
    )
})

test("the update rule button prompts and dispatches rule_update through the command boundary", async () => {
    // Arrange
    const answers = ["Updated rule", "Updated text"]
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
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
        dialog: {
            prompt() {
                return answers.shift() ?? null
            },
            select: dialogSelecting("open_rules"),
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-rule-update-R-0001")

    // Assert
    assert.equal(rpcMethods(fixture).includes("rule_update"), true)
    assert.equal(fixture.dialogCalls.filter((call) => call.kind === "prompt").length, 2)
})

test("the rules review button starts a due review through the command boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            rules_review_status: { result: { due: true, task_id: "T-0099" } },
            rules_review: { result: { created: true, task_id: "T-0099" } },
        }),
        dialog: { confirm: () => true, select: dialogSelecting("open_rules") },
    })
    const { task, panel } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-fleet-actions")
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-rules-review")

    // Assert
    assert.equal(rpcMethods(fixture).includes("rules_review"), true)
})

test("the task card press queries detail through the show boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-card-T-0001")

    // Assert
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "call" && call.input.method === "show"),
        true,
    )
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "open" && call.id === "task"),
        true,
    )
})

test("the detail refresh button reloads the open task through the show boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-refresh")

    // Assert
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "call" && call.input.method === "show"),
        true,
    )
})

test("the detail close button clears detail without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    fixture.rpcCalls.length = 0
    const signalFires = fixture.signalFires()

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-close")

    // Assert
    assert.equal(fixture.signalFires() > signalFires, true)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the detail back button without history does not query the show boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-back")

    // Assert
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the detail trail button selecting the open task does not query the show boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    await activateDetailButton(detailDialog, task, "fleet-detail-tab-activity")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-trail-0")

    // Assert
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the detail parent link opens the linked task through the show boundary", async () => {
    // Arrange
    const linkedTask = { ...sampleTask, id: "T-0009", title: "Parent task" }
    const childTask = { ...sampleTask, parent_id: "T-0009" }
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [childTask, linkedTask] },
            show: (call: RpcCallRecord) => ({
                result: (call.input.params as Record<string, unknown>).id === "T-0009" ? linkedTask : childTask,
            }),
        }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-meta-link-3")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "call").map((call) => call.input),
        [{ root: "/repo", method: "show", params: { id: "T-0009", reviews: true } }],
    )
})

test("the add attachment button prompts and dispatches attach_file through the command boundary", async () => {
    // Arrange
    const answers = ["notes.txt", "text/plain", "YWJj"]
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [sampleTask] },
            show: { result: attachmentTask },
        }),
        dialog: {
            prompt() {
                return answers.shift() ?? null
            },
        },
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    await activateDetailButton(detailDialog, task, "fleet-detail-tab-files")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-attachment-add")

    // Assert
    assert.equal(rpcMethods(fixture).includes("attach_file"), true)
})

test("the open attachment button queries open_attachment and shows an alert", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [sampleTask] },
            show: { result: attachmentTask },
            open_attachment: { result: { content_base64: "YWJj" } },
        }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    await activateDetailButton(detailDialog, task, "fleet-detail-tab-files")
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-attachment-open-att1")

    // Assert
    assert.equal(rpcMethods(fixture).includes("open_attachment"), true)
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "alert" && call.options?.title === "Attachment notes.txt"),
        true,
    )
})

test("the remove attachment button confirms and dispatches remove_attachment through the command boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [sampleTask] },
            show: { result: attachmentTask },
        }),
        dialog: { confirm: () => true },
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    await activateDetailButton(detailDialog, task, "fleet-detail-tab-files")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-attachment-remove-att1")

    // Assert
    assert.equal(rpcMethods(fixture).includes("remove_attachment"), true)
})

test("the task actions entry in Fleet actions opens the task selection dialog through the host boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
        dialog: { select: dialogSelecting("task") },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "select" && call.options?.title === "Task actions"),
        true,
    )
})

test("the fleet actions button opens the fleet selection dialog through the host boundary", async () => {
    // Arrange
    const { fixture, task, panel } = await startedPlugin()
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "select" && call.options?.title === "Fleet actions"),
        true,
    )
})

test("the open loop entry in Fleet actions opens the loop session through the tab boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ loop: { session: "ses_loop", parent: "ses_parent", running: true } }),
        dialog: { select: dialogSelecting("loop") },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.tabOpenCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    assert.deepEqual(fixture.tabOpenCalls, [{ sessionId: "ses_loop", focus: true }])
})

test("the orchestrator entry in Fleet actions opens the parent session through the tab boundary", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ loop: { session: "ses_loop", parent: "ses_parent", running: true } }),
        dialog: { select: dialogSelecting("orchestrator") },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.tabOpenCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-fleet-actions")

    // Assert
    assert.deepEqual(fixture.tabOpenCalls, [{ sessionId: "ses_parent", focus: true }])
})

test("keeps the loop and orchestrator actions out of the toolbar when the Fleet loop has an orchestrator parent", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ loop: { session: "ses_loop", parent: "ses_parent", running: true } }),
    })
    const { panel } = await startedPlugin(fixture)

    // Act
    const node = renderedNode(panel)

    // Assert
    assert.equal(findUiNode(node, "fleet-open-loop"), undefined)
    assert.equal(findUiNode(node, "fleet-open-orchestrator"), undefined)
})

test("the packaged GUI sidebar Restart loop button restarts the loop with fixed copy and refreshes loop state", async () => {
    // Arrange
    let loopSession = "ses_loop"
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({
            loop: () => ({ paused: false, running: true, ticks: 3, session: loopSession }),
            restart_loop: () => {
                loopSession = "ses_new"
                return { ok: true, action: "restarted", session: "ses_new", previous_session: "ses_loop" }
            },
        }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Fleet loop" ? "restart" : null),
            confirm: () => true,
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-loop")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls
            .filter((call) => call.method === "restart_loop")
            .map((call) => ({ method: call.method, input: call.input, directory: call.options?.directory })),
        [
            {
                method: "restart_loop",
                input: { root: "/repo", expected_session: "ses_loop", parent: "ses_main" },
                directory: "/repo",
            },
        ],
    )
    assert.equal(fixture.rpcCalls.filter((call) => call.method === "loop").length, 1)
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "Fleet loop restarted.",
        variant: "success",
    })
})

test("the packaged GUI popup Restart loop button sends restart_loop and toasts fixed copy", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [],
        rpc: rpcWith({
            loop: { paused: false, running: true, ticks: 3, session: "ses_loop" },
            restart_loop: { ok: true, action: "restarted", session: "ses_new", previous_session: "ses_loop" },
        }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Fleet loop" ? "restart" : null),
            confirm: () => true,
        },
    })
    const { task, dialog, command } = startPlugin(fixture)
    await runCommand(command("open"), task)
    fixture.rpcCalls.length = 0

    // Act
    await activateDialogButton(dialog, task, "fleet-loop", { sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "restart_loop").map((call) => call.input),
        [{ root: "/repo", expected_session: "ses_loop", parent: "ses_main" }],
    )
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "Fleet loop restarted.",
        variant: "success",
    })
})

test("the packaged GUI restart hides internal failure details from the toast", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({
            loop: { paused: false, running: true, ticks: 3, session: "ses_loop" },
            restart_loop: {
                ok: false,
                action: "failed",
                error: "engine refused ses_abc at /Users/dev/project/.fleet/board.sqlite3",
                next_step: "Run fleet_status.",
            },
        }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Fleet loop" ? "restart" : null),
            confirm: () => true,
        },
    })
    const { task, panel } = await startedPlugin(fixture)

    // Act
    await activateButton(panel, task, "fleet-loop")

    // Assert
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "Fleet loop restart failed. Check Fleet loop status, then try again.",
        variant: "error",
    })
})

test("the Fleet loop menu restart cancel sends no request", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        rpc: rpcWith({
            loop: { paused: false, running: true, ticks: 3, session: "ses_loop" },
        }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Fleet loop" ? "restart" : null),
            confirm: () => false,
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-loop")

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "confirm"),
        true,
    )
    assert.equal(fixture.rpcCalls.filter((call) => call.method === "restart_loop").length, 0)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the popup dialog renderer uses compact list layout by default", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [],
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, dialog, command } = startPlugin(fixture)
    await runCommand(command("open"), task)
    const viewFixture = createFakeView()

    // Act
    const node = dialog.render(viewFixture.view, { data: { sessionId: "ses_main", directory: "/repo" } })

    // Assert
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(viewFixture.memos[0]?.key, "fleet-panel")
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-add")?.props.text, "+")
    assert.equal(findUiNode(node, "fleet-refresh")?.props.text, "↻")
    assert.equal(node?.props.pad, 12)
    assert.ok(findUiNode(node, "fleet-list"))
    assert.ok(findUiNode(node, "fleet-card-T-0001"))
    assert.equal(findUiNode(node, "fleet-columns"), undefined)
    assert.equal(findUiNode(node, "fleet-footer-version")?.text, "plugin ?")
})

test("the popup dialog renderer falls back to an empty session when data is missing", () => {
    // Arrange
    const { dialog } = startPlugin()

    // Act
    const node = dialog.render(createFakeView().view, {})

    // Assert
    assert.equal(node?.props.key, "fleet-panel")
    assert.equal(findUiNode(node, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(node, "fleet-add")?.props.disabled, true)
    assert.equal(findUiNode(node, "fleet-directory"), undefined)
})

test("the task detail dialog renderer falls back to an empty session when data is missing", () => {
    // Arrange
    const { detailDialog } = startPlugin()

    // Act
    const node = detailDialog.render(createFakeView().view, {})

    // Assert
    assert.equal(node, null)
})

test("a failing server response surfaces the board error and retry control", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin(createFailingRpcHostFixture())
    panel.onFocus?.(props)

    // Act
    await task.runAll()

    // Assert
    const node = renderedNode(panel)
    assert.deepEqual(
        fixture.rpcCalls.map((call) => call.method),
        ["ensure"],
    )
    assert.equal(findUiNode(node, "fleet-error-text")?.text, "server offline")
    assert.equal(findUiNode(node, "fleet-retry")?.type, "button")
    assert.equal(findUiNode(node, "fleet-loading"), undefined)
})

test("a routed session change schedules and loads the new workspace", async () => {
    // Arrange
    const { fixture, task } = startPlugin()

    // Act
    await emitRoutedSession(fixture, task, { id: "ses_other", directory: "/other" })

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

test("the view palette command toggles the board from the side panel to the popup and loads it", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin(
        createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] }),
    )

    // Act
    await runCommand(command("view"), task)

    // Assert
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "open"),
        true,
    )
    assert.equal(rpcMethods(fixture).includes("ensure"), true)
    assert.equal(rpcMethods(fixture).includes("board_tasks"), true)
    assert.equal(rpcMethods(fixture).includes("status"), true)
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "Fleet board opens as a popup.", variant: "default" })
})

test("the run palette command focuses the routed session and dispatches a parented forced tick", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin(
        createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] }),
    )

    // Act
    await runCommand(command("run"), task)

    // Assert
    assert.equal(rpcMethods(fixture)[0], "ensure")
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "tick").map((call) => call.input),
        [{ root: "/repo", force: true, parent: "ses_main" }],
    )
    assert.deepEqual(fixture.toastCalls.at(-1), { title: "tick started", variant: "success" })
    assert.equal(
        fixture.toastCalls.some((call) => call.title === "no workspace folder is available"),
        false,
    )
})

test("the add palette command focuses the routed session, prompts, and dispatches add", async () => {
    // Arrange
    const answers = ["New task", ""]
    const fixture = createPsychoscriptHostFixture({
        routed,
        tabs: [{ sessionId: "ses_main" }],
        dialog: {
            prompt() {
                return answers.shift() ?? null
            },
        },
    })
    const { task, command } = startPlugin(fixture)

    // Act
    await runCommand(command("add"), task)

    // Assert
    assert.equal(rpcMethods(fixture)[0], "ensure")
    assert.equal(
        fixture.rpcCalls.some((call) => call.method === "call" && call.input.method === "add"),
        true,
    )
    assert.equal(
        fixture.toastCalls.some((call) => call.title === "no workspace folder is available"),
        false,
    )
})

test("the pause palette command focuses the routed session and dispatches pause", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] })
    const { task, command } = startPlugin(fixture)

    // Act
    await runCommand(command("pause"), task)

    // Assert
    assert.equal(rpcMethods(fixture)[0], "ensure")
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "pause").map((call) => call.input),
        [{ root: "/repo" }],
    )
    assert.equal(
        fixture.toastCalls.some((call) => call.title === "no workspace folder is available"),
        false,
    )
})

test("the resume palette command focuses the routed session and dispatches resume", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] })
    const { task, command } = startPlugin(fixture)

    // Act
    await runCommand(command("resume"), task)

    // Assert
    assert.equal(rpcMethods(fixture)[0], "ensure")
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "resume").map((call) => call.input),
        [{ root: "/repo" }],
    )
    assert.equal(
        fixture.toastCalls.some((call) => call.title === "no workspace folder is available"),
        false,
    )
})

test("the context palette command focuses the routed session, queries context, and shows an alert", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({ routed, tabs: [{ sessionId: "ses_main" }] })
    const { task, command } = startPlugin(fixture)

    // Act
    await runCommand(command("context"), task)

    // Assert
    assert.equal(rpcMethods(fixture)[0], "ensure")
    assert.equal(rpcMethods(fixture).includes("context"), true)
    assert.equal(
        fixture.dialogCalls.some((call) => call.kind === "alert"),
        true,
    )
})

test("a palette run command without a routed session reports no workspace folder", async () => {
    // Arrange
    const { fixture, task, command } = startPlugin()

    // Act
    await runCommand(command("run"), task)

    // Assert
    assert.equal(fixture.rpcCalls.length, 0)
    assert.deepEqual(fixture.toastCalls.at(-1), {
        title: "no workspace folder is available",
        variant: "error",
    })
})

function detailHandlers(): BoardViewHandlers {
    const noop = () => {}
    return {
        refresh: noop,
        tick: noop,
        pause: noop,
        resume: noop,
        restartLoop: noop,
        add: noop,
        search: noop,
        clearFilter: noop,
        chooseBoardTags: noop,
        chooseColumnTags: noop,
        toggleSync: noop,
        chooseSort: noop,
        flipSort: noop,
        switchView: noop,
        openTask: noop,
        taskActions: noop,
        fleetActions: noop,
        openRules: noop,
        closeRules: noop,
        refreshRules: noop,
        closeGlossary: noop,
        refreshGlossary: noop,
        addRule: noop,
        updateRule: noop,
        archiveRule: noop,
        reviewRules: noop,
        closeDetail: noop,
        refreshDetail: noop,
        addAttachment: noop,
        openAttachment: noop,
        removeAttachment: noop,
        backDetail: noop,
        jumpDetail: noop,
        openLinkedTask: noop,
        openLoop: noop,
        openOrchestrator: noop,
    }
}

function createHost(
    fixture: PsychoscriptHostFixture = createPsychoscriptHostFixture(),
    task: FakeTask = createFakeTask(),
) {
    return {
        fixture,
        task,
        host: hostModule.createPsychoscriptHost(
            fixture.ctx,
            createFakeUi(),
            task.task,
            boardModelModule.PANEL_DESIGN_TOKENS,
        ),
    }
}

test("the host adapter returns the routed session id and directory", () => {
    // Arrange
    const { host } = createHost(createPsychoscriptHostFixture({ routed }))

    // Act
    const routedSession = host.routedSession()

    // Assert
    assert.deepEqual(routedSession, routed)
})

test("the host adapter returns no routed session when none is routed", () => {
    // Arrange
    const { host } = createHost()

    // Act
    const routedSession = host.routedSession()

    // Assert
    assert.equal(routedSession, null)
})

test("the host adapter returns no routed session when the directory is empty", () => {
    // Arrange
    const { host } = createHost(createPsychoscriptHostFixture({ routed: { id: "ses_main", directory: "" } }))

    // Act
    const routedSession = host.routedSession()

    // Assert
    assert.equal(routedSession, null)
})

test("the host adapter availability reports a narrow layout and a matching shell tab", () => {
    // Arrange
    const { host } = createHost(createPsychoscriptHostFixture({ narrow: true, tabs: [{ sessionId: "ses_main" }] }))

    // Act
    const availability = host.availability("ses_main")

    // Assert
    assert.deepEqual(availability, { narrow: true, hasShellTab: true })
})

test("the host adapter availability reports no shell tab for an empty session id", () => {
    // Arrange
    const { host } = createHost(createPsychoscriptHostFixture({ narrow: false, tabs: [{ sessionId: "ses_main" }] }))

    // Act
    const availability = host.availability("")

    // Assert
    assert.deepEqual(availability, { narrow: false, hasShellTab: false })
})

test("the host adapter dialog prompt forwards its fields to the dialog service", async () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    await host.dialogs.prompt({ title: "Prompt", placeholder: "Type", initial: "Init" })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        { kind: "prompt", options: { title: "Prompt", placeholder: "Type", initial: "Init" } },
    ])
})

test("the host adapter dialog select forwards its fields to the dialog service", async () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    await host.dialogs.select({ title: "Select", options: [{ value: "a", label: "A" }], value: "a" })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        {
            kind: "select",
            options: { title: "Select", options: [{ value: "a", label: "A" }], value: "a" },
        },
    ])
})

test("the host adapter dialog confirm forwards its fields to the dialog service", async () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    await host.dialogs.confirm({ title: "Confirm", body: "Body", confirmLabel: "Yes", destructive: true })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        {
            kind: "confirm",
            options: { title: "Confirm", body: "Body", confirmLabel: "Yes", destructive: true },
        },
    ])
})

test("the host adapter dialog alert forwards its fields to the dialog service", async () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    await host.dialogs.alert({ title: "Alert", body: "Body" })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [{ kind: "alert", options: { title: "Alert", body: "Body" } }])
})

const hostNotifyCases: ReadonlyArray<{
    name: string
    variant: BoardNotifyVariant | undefined
    expected: Record<string, unknown>
}> = [
    { name: "success", variant: "success", expected: { title: "Saved", variant: "success" } },
    { name: "error", variant: "error", expected: { title: "Saved", variant: "error" } },
    { name: "warning", variant: "warning", expected: { title: "Saved", variant: "default", icon: "warning" } },
    { name: "default", variant: "default", expected: { title: "Saved", variant: "default" } },
    { name: "omitted", variant: undefined, expected: { title: "Saved", variant: "default" } },
    { name: "unknown", variant: "mystery" as BoardNotifyVariant, expected: { title: "Saved", variant: "default" } },
]

for (const entry of hostNotifyCases) {
    test(`the host adapter notify maps the ${entry.name} notice variant to a supported Desktop toast`, () => {
        // Arrange
        const { fixture, host } = createHost()

        // Act
        host.notify("Saved", entry.variant)

        // Assert
        assert.deepEqual(fixture.toastCalls, [entry.expected])
    })
}

test("the host adapter openSide opens the panel through the layout service", () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    host.openSide({ sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(fixture.layoutOpenCalls, [
        { panelId: "fleet", options: { sessionId: "ses_main", transition: "default" } },
    ])
})

test("the host adapter openPopup opens the board dialog through the dialog service", () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    host.openPopup({ sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        { kind: "open", id: "board", data: { sessionId: "ses_main", directory: "/repo" } },
    ])
})

test("the host adapter closePopup closes the board dialog through the dialog service", () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    host.closePopup()

    // Assert
    assert.deepEqual(fixture.dialogCalls, [{ kind: "close" }])
})

test("the host adapter openSession opens a focused tab through the tab service", () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    host.openSession("ses_main")

    // Assert
    assert.deepEqual(fixture.tabOpenCalls, [{ sessionId: "ses_main", focus: true }])
})

test("the host adapter hide tag controls and chips without tags", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [{ ...sampleTask, tags: undefined }] } }),
    })
    const { panel } = await startedPlugin(fixture)

    // Act
    const node = renderedNode(panel)

    // Assert
    assert.equal(findUiNode(node, "fleet-tag-filter"), undefined)
    assert.equal(findUiNode(node, "fleet-tag-ready"), undefined)
    assert.equal(findUiNode(node, "fleet-card-tags-T-0001"), undefined)
})

test("the filter menu Tags item prompts for tags without host requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [{ ...sampleTask, tags: ["core", "ui"] }] } }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Filter" ? "tags" : null),
            prompt() {
                return "core"
            },
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0
    fixture.dialogCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-filter")

    // Assert
    const prompts = fixture.dialogCalls.filter((call) => call.kind === "prompt")
    assert.equal(prompts.length, 1)
    assert.deepEqual(prompts[0]?.options, {
        title: "Filter by tags",
        placeholder: "tags, separated by spaces or commas",
        initial: undefined,
    })
    assert.equal(fixture.rpcCalls.length, 0)
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-filter")?.props.text, "Filter 1")
    assert.equal(findUiNode(node, "fleet-filter")?.props.pressed, true)
    assert.equal(findUiNode(node, "fleet-card-tags-T-0001")?.text, "#core #ui")
})

test("the filter menu Risky only item narrows cards without host requests", async () => {
    // Arrange
    const riskyTask = { ...sampleTask, id: "T-0002", title: "Risky task", risk: "risky" }
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask, riskyTask] } }),
        dialog: {
            select: (options: Record<string, unknown>) => (options.title === "Filter" ? "risky" : null),
        },
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-filter")

    // Assert
    assert.equal(fixture.rpcCalls.length, 0)
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-filter")?.props.text, "Filter 1")
    assert.equal(findUiNode(node, "fleet-filter")?.props.pressed, true)
    assert.equal(findUiNode(node, "fleet-card-T-0001"), undefined)
    assert.ok(findUiNode(node, "fleet-card-T-0002"))
})

test("the host adapter renderBoard delegates to the @opencode/ui view adapter", () => {
    // Arrange
    const { host } = createHost()
    const viewFixture = createFakeView()
    const model: BoardModel = boardModelModule.boardModel({ ...boardModelModule.initialBoardState(), version: 0 }, 0)
    const noop = () => {}
    const handlers: BoardViewHandlers = {
        refresh: noop,
        tick: noop,
        pause: noop,
        resume: noop,
        restartLoop: noop,
        add: noop,
        search: noop,
        clearFilter: noop,
        chooseBoardTags: noop,
        chooseColumnTags: noop,
        toggleSync: noop,
        chooseSort: noop,
        flipSort: noop,
        switchView: noop,
        openTask: noop,
        taskActions: noop,
        fleetActions: noop,
        openRules: noop,
        closeRules: noop,
        refreshRules: noop,
        closeGlossary: noop,
        refreshGlossary: noop,
        addRule: noop,
        updateRule: noop,
        archiveRule: noop,
        reviewRules: noop,
        closeDetail: noop,
        refreshDetail: noop,
        addAttachment: noop,
        openAttachment: noop,
        removeAttachment: noop,
        backDetail: noop,
        jumpDetail: noop,
        openLinkedTask: noop,
        openLoop: noop,
        openOrchestrator: noop,
    }

    // Act
    const rendered = host.renderBoard(viewFixture.view, model, handlers)

    // Assert
    assert.equal(rendered?.props.key, "fleet-panel")
    assert.equal(rendered?.props.minW, 0)
    assert.equal(rendered?.props.shrink, true)
    assert.equal(findUiNode(rendered, "fleet-title")?.text, "Fleet board")
    assert.equal(findUiNode(rendered, "fleet-loading-title")?.text, "Loading")
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0" }])
})

test("the host adapter taskDialog port opens the task detail dialog", () => {
    // Arrange
    const { fixture, host } = createHost()

    // Act
    host.taskDialog.open({ sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.deepEqual(fixture.dialogCalls, [
        { kind: "open", id: "task", data: { sessionId: "ses_main", directory: "/repo" } },
    ])
})

test("the host adapter taskDialog port closes the task detail dialog", () => {
    // Arrange
    const { fixture, host } = createHost()
    host.taskDialog.open({ sessionId: "ses_main", directory: "/repo" })
    fixture.dialogCalls.length = 0

    // Act
    host.taskDialog.close()

    // Assert
    assert.deepEqual(fixture.dialogCalls, [{ kind: "close" }])
})

test("the host adapter reports the side panel closed until it is opened or shown", () => {
    // Arrange
    const { host } = createHost()

    // Act
    const open = host.panelOpen()

    // Assert
    assert.equal(open, false)
})

test("the host adapter reports the side panel open after openSide", () => {
    // Arrange
    const { host } = createHost()

    // Act
    host.openSide({ sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(host.panelOpen(), true)
})

test("the host adapter reports the side panel open once the host rendered it", () => {
    // Arrange
    const { host } = createHost()

    // Act
    host.panelShown()

    // Assert
    assert.equal(host.panelOpen(), true)
})

test("the host adapter reports the side panel closed after the board popup replaces it", () => {
    // Arrange
    const { host } = createHost()
    host.openSide({ sessionId: "ses_main", directory: "/repo" })

    // Act
    host.openPopup({ sessionId: "ses_main", directory: "/repo" })

    // Assert
    assert.equal(host.panelOpen(), false)
})

test("the host adapter flips the side panel state when it toggles the panel", () => {
    // Arrange
    const { host } = createHost()
    host.togglePanel()
    const afterFirst = host.panelOpen()

    // Act
    host.togglePanel()

    // Assert
    assert.deepEqual([afterFirst, host.panelOpen()], [true, false])
})

test("the host adapter keeps the side panel state when the task dialog opens and closes", () => {
    // Arrange
    const { host } = createHost()
    host.openSide({ sessionId: "ses_main", directory: "/repo" })

    // Act
    host.taskDialog.open({ sessionId: "ses_main", directory: "/repo" })
    host.taskDialog.close()

    // Assert
    assert.equal(host.panelOpen(), true)
})

test("the host adapter renderTaskDetail delegates the task detail overlay to the view adapter", () => {
    // Arrange
    const { host } = createHost()
    const viewFixture = createFakeView()
    const state = {
        ...boardModelModule.initialBoardState(),
        version: 1,
        directory: "/repo",
        sessionId: "ses_main",
        loaded: true,
        tasks: [sampleTask],
        detail: { id: "T-0001", task: sampleTask, history: [], loading: false, error: "" },
    }
    const model = boardModelModule.boardModel(state, 1)
    const handlers = detailHandlers()

    // Act
    const rendered = host.renderTaskDetail(viewFixture.view, model, handlers)

    // Assert
    assert.equal(rendered?.props.key, "fleet-detail")
    assert.equal(findUiNode(rendered, "fleet-detail-title")?.text, "Migrate board view")
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-task-detail", version: "1:1" }])
})

test("the host adapter renderTaskDetail returns no node when no task detail is open", () => {
    // Arrange
    const { host } = createHost()
    const viewFixture = createFakeView()
    const model = boardModelModule.boardModel(boardModelModule.initialBoardState(), 0)

    // Act
    const rendered = host.renderTaskDetail(viewFixture.view, model, detailHandlers())

    // Assert
    assert.equal(rendered, null)
})

test("the host timer port schedules through task.delay and reschedules after each tick", () => {
    // Arrange
    const { host, task } = createHost()
    let ticks = 0
    host.timers.every(() => {
        ticks += 1
    }, 5000)

    // Act
    task.fireDelay(0)

    // Assert
    assert.equal(ticks, 1)
    assert.deepEqual(
        task.delays.map((delay) => delay.seconds),
        [5, 5],
    )
})

// Boundary kind (R-0003): collaboration test of the owned host timer adapter;
// the task handle is an injected fake that records delays.
test("the host once timer fires its callback and clears itself", () => {
    // Arrange
    const { host, task } = createHost()
    let fired = 0
    const timer = host.timers.once(() => {
        fired += 1
    }, 30_000)

    // Act
    task.fireDelay(0)
    timer.clear()

    // Assert
    assert.equal(fired, 1)
    assert.equal(task.delays[0]?.cancelled, false)
})

test("clearing a host timer cancels its pending task handle", () => {
    // Arrange
    const { host, task } = createHost()
    const timer = host.timers.every(() => {}, 5000)

    // Act
    timer.clear()

    // Assert
    assert.equal(task.delays[0]?.cancelled, true)
})

test("the host timer port stops rescheduling when its callback clears the timer", () => {
    // Arrange
    const { host, task } = createHost()
    let ticks = 0
    const timer = host.timers.every(() => {
        ticks += 1
        timer.clear()
    }, 5000)

    // Act
    task.fireDelay(0)

    // Assert
    assert.equal(ticks, 1)
    assert.equal(task.delays.length, 1)
})

test("the host timer port clears active timers when the window disposes", () => {
    // Arrange
    const { fixture, host, task } = createHost()
    host.timers.every(() => {}, 5000)

    // Act
    fixture.emitDisposing("reload")

    // Assert
    assert.equal(task.delays[0]?.cancelled, true)
})

test("the host adapter maps an RPC response without json or error fields", () => {
    // Arrange
    const response = { ok: true, status: 204, text: "" }

    // Act
    const mapped = hostModule.mapResponse(response)

    // Assert
    assert.deepEqual(mapped, { ok: true, status: 204, json: null, text: "", error: "" })
})

test("the host adapter maps an RPC response with json and error fields", () => {
    // Arrange
    const response = {
        ok: false,
        status: 503,
        json: { output: null },
        text: "unavailable",
        error: "server offline",
    }

    // Act
    const mapped = hostModule.mapResponse(response)

    // Assert
    assert.deepEqual(mapped, {
        ok: false,
        status: 503,
        json: { output: null },
        text: "unavailable",
        error: "server offline",
    })
})

test("the text dialog renders each line of its page", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    startPlugin(fixture)
    const textDialog = fixture.dialogs.find((entry) => entry.id === "text")
    if (!textDialog) throw new Error("plugin did not register the text dialog")

    // Act
    const node = textDialog.render(createFakeView().view, { data: { title: "Context", body: "one\ntwo" } })

    // Assert
    assert.ok(node && findUiNode(node, "fleet-text-line-0"))
    assert.ok(node && findUiNode(node, "fleet-text-line-1"))
})

test("the text dialog renders an empty page when it opens without data", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    startPlugin(fixture)
    const textDialog = fixture.dialogs.find((entry) => entry.id === "text")
    if (!textDialog) throw new Error("plugin did not register the text dialog")

    // Act
    const node = textDialog.render(createFakeView().view, {})

    // Assert
    assert.ok(node && findUiNode(node, "fleet-text-header"))
})

test("the capacity load control opens board details without bridge requests", async () => {
    // Arrange
    const { fixture, task, panel } = await startedPlugin()
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-load")

    // Assert
    assert.equal(fixture.dialogCalls.at(-1)?.kind, "alert")
    assert.equal(fixture.dialogCalls.at(-1)?.options?.title, "Board details")
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the List and Board controls switch presentation view without bridge requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-view-board")

    // Assert
    assert.ok(findUiNode(renderedNode(panel), "fleet-columns"))
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the Ready lane control filters the board without bridge requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-lane-ready")

    // Assert
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-lane-ready")?.props.pressed, true)
    assert.equal(findUiNode(node, "fleet-lane-all")?.props.pressed, false)
    assert.ok(findUiNode(node, "fleet-column-cards-ready"))
    assert.equal(findUiNode(node, "fleet-column-done"), undefined)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the Ready group toggle collapses the group without bridge requests", async () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({ board_tasks: { result: [sampleTask] } }),
    })
    const { task, panel } = await startedPlugin(fixture)
    fixture.rpcCalls.length = 0

    // Act
    await activateButton(panel, task, "fleet-group-toggle-ready")

    // Assert
    const node = renderedNode(panel)
    assert.equal(findUiNode(node, "fleet-group-toggle-ready")?.props.text, "▸ Ready 1")
    assert.equal(findUiNode(node, "fleet-column-cards-ready"), undefined)
    assert.equal(fixture.rpcCalls.length, 0)
})

test("the detail next control opens the adjacent task through the existing show query", async () => {
    // Arrange
    const second = { ...sampleTask, id: "T-0002", title: "Second task" }
    const fixture = createPsychoscriptHostFixture({
        rpc: rpcWith({
            board_tasks: { result: [sampleTask, second] },
            show: (call: RpcCallRecord) => ({
                result: (call.input.params as Record<string, unknown>).id === "T-0002" ? second : sampleTask,
            }),
        }),
    })
    const { task, panel, detailDialog } = await startedPlugin(fixture)
    await activateButton(panel, task, "fleet-card-T-0001")
    fixture.rpcCalls.length = 0

    // Act
    await activateDetailButton(detailDialog, task, "fleet-detail-next")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.filter((call) => call.method === "call").map((call) => call.input),
        [{ root: "/repo", method: "show", params: { id: "T-0002", reviews: true } }],
    )
})
