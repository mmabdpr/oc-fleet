import assert from "node:assert/strict"
import test from "node:test"
import {
    createFailingLayoutHostFixture,
    createFailingRpcHostFixture,
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
    findUiNode,
    loadPsychoscript,
    psychoscriptPath,
    PsychoscriptHostUnavailableError,
    type FakeTask,
    type FakeUiNode,
    type FakeView,
    type HostModule,
    type PsychoscriptCommandSpec,
    type PsychoscriptHostContext,
    type PsychoscriptHostFixture,
    type PsychoscriptPanelSpec,
    type PsychoscriptPanelProps,
} from "./support/psychoscript.ts"

// Boundary kind (R-0003): true external-boundary integration against the
// pinned Psychoscript host contract. The host fixture models the documented
// host surface (defineWindow, ctx services, AddPanel/AddCommand, Layout,
// Server, signal, task) without importing or mocking unowned host types. Inner
// shell and bridge behavior is exercised separately with owned ports.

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
    command: PsychoscriptCommandSpec
} {
    loadWindowHalf(taskFixture.task).setup(fixture.ctx)
    const panel = fixture.panels[0]
    const command = fixture.commands[0]
    if (!panel || !command) throw new Error("plugin did not register its panel and command")
    return { fixture, task: taskFixture, panel, command }
}

const props: PsychoscriptPanelProps = { sessionId: "ses_main", directory: "/repo" }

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

test("the plugin registers one panel and one command for every session layout", () => {
    // Arrange
    const fixture = createPsychoscriptHostFixture()
    const task = createFakeTask()

    // Act
    const { panel, command } = startPlugin(fixture, task)

    // Assert
    assert.equal(fixture.panels.length, 1)
    assert.equal(fixture.commands.length, 1)
    assert.equal(fixture.contributions.length, 2)
    assert.equal(fixture.routedListeners.length, 1)
    assert.equal(task.queue.length, 0)
    assert.equal(panel.id, "fleet")
    assert.equal(panel.title, "Fleet")
    assert.equal(panel.description, "Fleet board shell")
    assert.equal(panel.icon, "window-analytics")
    assert.equal(panel.order, 40)
    assert.deepEqual(panel.mobile, { title: "Fleet", order: 40, kind: "drawer", icon: "window-analytics" })
    assert.equal(typeof panel.render, "function")
    assert.equal(typeof panel.onFocus, "function")
    assert.deepEqual(
        {
            id: command.id,
            title: command.title,
            description: command.description,
            keywords: command.keywords,
            section: command.section,
            slash: command.slash,
            requiresSession: command.requiresSession,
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
    command.run()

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
        command.run()
    } catch (error) {
        failure = error
    }

    // Assert
    assert.ok(failure instanceof PsychoscriptHostUnavailableError)
    assert.equal(failure.message, "layout service unavailable")
    assert.deepEqual(fixture.layoutCalls, [{ panelId: "fleet", options: { transition: "default" } }])
})

test("the idle panel renders its status and four action buttons through the host UI adapter", () => {
    // Arrange
    const { panel } = startPlugin()
    const viewFixture = createFakeView()

    // Act
    const node = renderedNode(panel, viewFixture.view)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "0:0" }])
    assert.equal(viewFixture.handlerCount(), 4)
    assert.equal(node.type, "col")
    assert.equal(node.props.key, "fleet-panel")
    const status = findUiNode(node, "status")
    assert.equal(status?.type, "text")
    assert.equal(status?.text, "Open a session to inspect the fleet board.")
    assert.equal(status?.props.color, "text-weak")
    const refresh = findUiNode(node, "fleet-refresh")
    const tick = findUiNode(node, "fleet-tick")
    const pause = findUiNode(node, "fleet-pause")
    const resume = findUiNode(node, "fleet-resume")
    assert.equal(refresh?.props.text, "Refresh")
    assert.equal(refresh?.props.disabled, false)
    assert.equal(tick?.props.text, "Run tick")
    assert.equal(tick?.props.disabled, true)
    assert.equal(pause?.props.text, "Pause")
    assert.equal(pause?.props.disabled, true)
    assert.equal(resume?.props.text, "Resume")
    assert.equal(resume?.props.disabled, true)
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

test("running the focus refresh ensures the workspace then queries loop through the host adapter", async () => {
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
            {
                rpcId: "oc-fleet",
                method: "ensure",
                input: { root: "/repo" },
                directory: "/repo",
            },
            {
                rpcId: "oc-fleet",
                method: "loop",
                input: { root: "/repo" },
                directory: "/repo",
            },
        ],
    )
    assert.equal(fixture.signalFires(), 2)
    assert.equal(task.queue.length, 0)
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
        ],
    )
    assert.equal(fixture.signalFires(), 2)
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

test("the panel renders the ready shell after a refresh", async () => {
    // Arrange
    const { panel, task } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()
    const viewFixture = createFakeView()

    // Act
    const node = renderedNode(panel, viewFixture.view)

    // Assert
    assert.deepEqual(viewFixture.memos, [{ key: "fleet-panel", version: "2:2" }])
    assert.equal(findUiNode(node, "status")?.text, "Fleet board ready.")
    assert.equal(findUiNode(node, "loop")?.text, "Loop: running, 3 ticks")
    assert.equal(findUiNode(node, "fleet-refresh")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-tick")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-pause")?.props.disabled, false)
    assert.equal(findUiNode(node, "fleet-resume")?.props.disabled, false)
})

test("the panel refresh button ensures the workspace then queries loop through the host adapter", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-refresh")

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => call.method),
        ["ensure", "loop", "ensure", "loop"],
    )
    assert.equal(fixture.signalFires(), 4)
})

test("the panel Run tick button sends a forced tick command through the host adapter", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-tick")

    // Assert
    assert.deepEqual(fixture.rpcCalls.at(-1), {
        rpcId: "oc-fleet",
        method: "tick",
        input: { root: "/repo", force: true },
        options: { directory: "/repo" },
    })
    assert.equal(fixture.signalFires(), 4)
})

test("the panel Pause button sends the pause command", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-pause")

    // Assert
    assert.equal(fixture.rpcCalls.at(-1)?.method, "pause")
    assert.deepEqual(fixture.rpcCalls.at(-1)?.input, { root: "/repo" })
})

test("the panel Resume button sends the resume command", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin()
    panel.onFocus?.(props)
    await task.runAll()

    // Act
    await activateButton(panel, task, "fleet-resume")

    // Assert
    assert.equal(fixture.rpcCalls.at(-1)?.method, "resume")
    assert.deepEqual(fixture.rpcCalls.at(-1)?.input, { root: "/repo" })
})

test("a failing server response is surfaced by the command failure double before querying loop", async () => {
    // Arrange
    const { fixture, task, panel } = startPlugin(createFailingRpcHostFixture())
    panel.onFocus?.(props)

    // Act
    await task.runAll()

    // Assert
    assert.deepEqual(
        fixture.rpcCalls.map((call) => call.method),
        ["ensure"],
    )
    assert.equal(fixture.signalFires(), 2)
})

test("the panel renders the server error returned by the panel failure double", async () => {
    // Arrange
    const { task, panel } = startPlugin(createFailingRpcHostFixture())
    panel.onFocus?.(props)
    await task.runAll()
    const viewFixture = createFakeView()

    // Act
    const node = renderedNode(panel, viewFixture.view)

    // Assert
    const status = findUiNode(node, "status")
    assert.equal(status?.text, "server offline")
    assert.equal(status?.props.color, "status-danger")
    assert.equal(findUiNode(node, "fleet-tick")?.props.disabled, true)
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
