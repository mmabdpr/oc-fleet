import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { createSignal } from "solid-js"
import type { JSX } from "solid-js"
import { render } from "solid-js/web"
import { Command, MenuItem, Panel, TitlebarItem } from "@opencode/plugin/gui"
import plugin, { Board, RulesPanel, TaskDetailPanel, type ShellContext } from "../src/gui.tsx"
import { FleetGui } from "../src/gui-ipc"
import type * as GuiIpc from "../src/gui-ipc"
import type { BoardTask, GuiSession, LoopInfo, ProjectRule, Status, TaskDetail, TaskLink } from "../src/gui-controller"
import type { ColumnSorts, SortKey } from "../src/ui-model"

const ipc = vi.hoisted(() => ({ callServer: vi.fn(), clearInbox: vi.fn() }))

vi.mock("../src/gui-ipc", async (importOriginal) => {
    const actual = await importOriginal<typeof GuiIpc>()
    return { ...actual, callServer: ipc.callServer, clearInbox: ipc.clearInbox }
})

// Collaboration tests: the JSX shell receives a narrow host context double. The
// double renders real DOM nodes for the host's Button/Dialog primitives, so the
// tests drive the same handlers a desktop user drives.

const buttonHandlers = new WeakMap<HTMLButtonElement, (event: MouseEvent) => void>()

function FakeButton(props: Parameters<ShellContext["ui"]["Button"]>[0]) {
    const handler = (event: MouseEvent) => props.onClick?.(event)
    const element = (
        <button
            type="button"
            disabled={props.disabled}
            data-variant={props.variant ?? "neutral"}
            data-busy={String(props.busy ?? false)}
            onClick={handler}
        >
            {props.children}
        </button>
    ) as HTMLButtonElement
    buttonHandlers.set(element, handler)
    return element
}

function invokeButton(element: HTMLButtonElement) {
    const handler = buttonHandlers.get(element)
    if (!handler) throw new Error("button handler not found")
    handler(new MouseEvent("click"))
}

function FakeDialog(props: Parameters<ShellContext["ui"]["Dialog"]>[0]) {
    return (
        <div data-dialog={props.title} data-description={props.description} data-size={props.size}>
            {props.children}
            {props.footer}
        </div>
    )
}

type DialogHandle = { close: () => void }

type Registration = { token: unknown; factory: () => unknown }

type Handler = (input: unknown) => unknown

async function flush(rounds = 40) {
    for (let index = 0; index < rounds; index += 1) await Promise.resolve()
}

function session(overrides: Partial<GuiSession> = {}): GuiSession {
    return { directory: "/repo", id: "ses_current", server: { id: "srv_1" }, ...overrides }
}

function status(overrides: Partial<Status> = {}): Status {
    return {
        root: "/repo",
        counts: { ready: 1, doing: 2, review: 3, blocked: 4, done: 5 },
        wip: { doing: 2, max: 4, load: 2, max_load: 4, mode: "auto" },
        needs_tick: true,
        reasons: ["alpha", "beta"],
        in_flight: [],
        reviews_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        ...overrides,
    }
}

function boardTask(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0001",
        title: "Implement the thing",
        status: "ready",
        size: "S",
        risk: "standard",
        priority: 50,
        approvals: 0,
        review_count: 0,
        deps: [],
        lease_expired: false,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        ...overrides,
    }
}

function loopInfo(overrides: Partial<LoopInfo> = {}): LoopInfo {
    return { paused: false, running: true, ticks: 3, ...overrides }
}

function projectRule(overrides: Partial<ProjectRule> = {}): ProjectRule {
    return {
        id: "R-0001",
        title: "Rule title",
        text: "Rule text",
        kind: "requirement",
        severity: "must",
        enforcement: "command",
        scope: ["src"],
        source: "user",
        active: true,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        ...overrides,
    }
}

function taskDetail(overrides: Partial<TaskDetail> = {}): TaskDetail {
    return {
        id: "T-0001",
        title: "Alpha",
        status: "doing",
        touches: [],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 2,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 1,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 1,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

function link(overrides: Partial<TaskLink> = {}): TaskLink {
    return { id: "T-0000", title: "Linked task", status: "ready", ...overrides }
}

function boardLaneTasks(): BoardTask[] {
    return [
        boardTask({
            id: "T-0001",
            status: "ready",
            title: "Alpha",
            owner: "fleet-worker",
            deps: ["T-0000"],
            review_count: 2,
            approvals: 1,
            lease_expired: true,
            integrated_at: "2026-01-03T00:00:00Z",
            risk: "risky",
            priority: 90,
            delivery: {
                pull_request_number: 42,
                checks_state: "green",
                review_state: "approved",
                base_branch: "fleet/T-0000",
                stack_parent_id: "T-0000",
                stack_order: 2,
            },
        }),
        boardTask({ id: "T-0002", status: "backlog", title: "Beta" }),
        boardTask({ id: "T-0003", status: "doing", title: "Gamma", blocked_reason: "waiting" }),
        boardTask({ id: "T-0004", status: "cancelled", title: "Delta", blocked_reason: "obsolete" }),
        boardTask({ id: "T-0005", status: "done", title: "Epsilon", integrated_at: "2026-01-03T00:00:00Z" }),
        boardTask({
            id: "T-0006",
            status: "blocked",
            title: "Zeta",
            delivery: { pull_request_number: 7 },
        }),
    ]
}

function boardHarness(
    options: {
        tasks?: BoardTask[]
        status?: () => Status
        loop?: () => LoopInfo | null
    } = {},
) {
    const tasks = options.tasks ?? []
    const statusValue = options.status ?? (() => status())
    const loopValue = options.loop ?? (() => loopInfo())
    return createHarness({
        ensure: () => ({ result: { ok: true, initialized: true } }),
        board_tasks: () => ({ result: tasks }),
        status: () => ({ result: statusValue() }),
        loop: () => loopValue(),
        log: () => Promise.reject(new Error("log down")),
        list: () => ({ result: tasks }),
        add: () => ({ result: { id: "T-0100", title: "new", status: "ready" } }),
    })
}

function divByText(container: HTMLElement, text: string, style?: (element: HTMLElement) => boolean) {
    const found = [...container.querySelectorAll<HTMLElement>("div")].find(
        (element) => element.textContent === text && (!style || style(element)),
    )
    if (!found) throw new Error(`div not found: ${text}`)
    return found
}

function clickableCard(container: HTMLElement, text: string) {
    const found = [...container.querySelectorAll<HTMLElement>("div")].find(
        (element) => element.textContent?.includes(text) && element.style.cursor === "pointer",
    )
    if (!found) throw new Error(`clickable card not found: ${text}`)
    return found
}

function createHarness(handlers: Record<string, Handler> = {}) {
    const calls: Array<{ method: string; input: Record<string, unknown> }> = []
    const bridge = {
        call: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: String(input.method), input })
            const handler = handlers[String(input.method)]
            return handler ? await handler(input) : { result: {} }
        }),
        tick: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: "tick", input })
            const handler = handlers.tick
            return handler ? await handler(input) : { started: true }
        }),
        pause: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: "pause", input })
            const handler = handlers.pause
            return handler ? await handler(input) : {}
        }),
        resume: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: "resume", input })
            const handler = handlers.resume
            return handler ? await handler(input) : {}
        }),
        loop: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: "loop", input })
            const handler = handlers.loop
            return handler ? await handler(input) : null
        }),
    }

    const toasts: Array<{ title?: string; description?: string; variant?: string }> = []
    const tabs: Array<{ server: string; id: string }> = []
    const openShellTabs: Array<{ key: string; session?: { id: string; server: { id: string } } }> = [
        { key: "draft-1" },
        { key: "tab-other", session: { id: "ses_other", server: { id: "srv_1" } } },
        { key: "tab-other-server", session: { id: "ses_current", server: { id: "srv_2" } } },
        { key: "tab-current", session: { id: "ses_current", server: { id: "srv_1" } } },
    ]
    const tabList = vi.fn(() => openShellTabs)
    const dialogs = {
        alert: vi.fn(async (_options: unknown) => undefined),
        prompt: vi.fn(async (_options: unknown): Promise<string | undefined> => undefined),
        select: vi.fn<ShellContext["dialogs"]["select"]>(async () => undefined),
        confirm: vi.fn<ShellContext["dialogs"]["confirm"]>(async () => false),
    }
    const handles: Array<{ render: (dialog: DialogHandle) => JSX.Element; handle: DialogHandle }> = []
    const layout = {
        narrow: vi.fn(() => false),
        close: vi.fn(),
        open: vi.fn(),
        stored: vi.fn<(target: unknown) => readonly string[]>(() => []),
        side: { opened: vi.fn(() => false), toggle: vi.fn() },
    }
    const view: { value: { mode: "side" | "popup" } | undefined } = { value: undefined }
    const sortStore: { value: Record<string, { key: string; direction: string }> | undefined } = { value: undefined }
    const registrations: Registration[] = []

    const shell: ShellContext = {
        t: (key) => key,
        main: () => bridge,
        ui: { Button: FakeButton, Dialog: FakeDialog },
        dialogs: {
            alert: dialogs.alert,
            prompt: dialogs.prompt,
            select: dialogs.select as unknown as ShellContext["dialogs"]["select"],
            confirm: dialogs.confirm,
        },
        toast: {
            show: (options) => {
                toasts.push(options)
                return { dismiss: vi.fn() }
            },
        },
        tabs: {
            open: (target) => {
                tabs.push({ server: target.server, id: target.id })
            },
        },
    }

    const setup = {
        ...shell,
        id: "oc-fleet",
        tabs: { open: shell.tabs.open, list: tabList },
        sessions: {
            current: vi.fn(() => undefined as GuiSession | undefined),
            list: vi.fn<() => Array<{ id: string; location?: { directory: string } }>>(() => []),
        },
        storage: {
            store: (key: string) =>
                key === "board-sort"
                    ? {
                          get value() {
                              return sortStore.value
                          },
                          ready: () => true,
                          set: (next: Record<string, { key: string; direction: string }>) => {
                              sortStore.value = next
                          },
                          update: (update: (draft: Record<string, { key: string; direction: string }>) => void) => {
                              const draft = { ...(sortStore.value ?? {}) }
                              update(draft)
                              sortStore.value = draft
                          },
                      }
                    : {
                          get value() {
                              return view.value
                          },
                          update: (update: (draft: { mode: "side" | "popup" }) => void) => {
                              const draft = { ...(view.value ?? { mode: "side" as const }) }
                              update(draft)
                              view.value = draft
                          },
                      },
        },
        layout,
        dialogs: {
            ...dialogs,
            open: (render: (dialog: DialogHandle) => JSX.Element) => {
                const handle: DialogHandle = { close: vi.fn() }
                handles.push({ render, handle })
                return handle
            },
        },
        add: (token: unknown, factory: () => unknown) => {
            registrations.push({ token, factory })
        },
    }

    return { bridge, calls, toasts, tabs, dialogs, handles, layout, view, registrations, setup, shell, tabList }
}

function registration(harness: ReturnType<typeof createHarness>, token: unknown) {
    const found = harness.registrations.find((item) => item.token === token)
    if (!found) throw new Error("registration not found")
    return found.factory() as {
        list?: (input: { open: string[] }) => unknown[]
        render?: (input: { session: GuiSession }) => JSX.Element
        run?: () => unknown
        title?: string
    }
}

type BridgeMethod = (input: Record<string, unknown>) => Promise<unknown>
type Bridge = Record<string, BridgeMethod>

function bridgeHost() {
    const provided: Array<{ token: unknown; value: Bridge }> = []
    const host = {
        provide: (token: unknown, value: Bridge) => {
            provided.push({ token, value })
        },
    }
    return { host, provided }
}

function providedBridge() {
    const { host, provided } = bridgeHost()
    plugin.main!(host as never)
    const bridge = provided[0]?.value
    if (!bridge) throw new Error("bridge not provided")
    return { host, bridge }
}

function commandRegistration(harness: ReturnType<typeof createHarness>, id: string) {
    const commands = harness.registrations
        .filter((item) => item.token === Command)
        .map((item) => item.factory() as { id: string; run: () => unknown })
    const found = commands.find((item) => item.id === id)
    if (!found) throw new Error(`command not found: ${id}`)
    return found
}

function mount(element: () => JSX.Element) {
    const container = document.createElement("div")
    document.body.append(container)
    const dispose = render(element, container)
    return { container, dispose }
}

function buttons(container: HTMLElement): HTMLButtonElement[] {
    return [...container.querySelectorAll("button")]
}

function button(container: HTMLElement, text: string): HTMLButtonElement {
    const found = buttons(container).find((item) => item.textContent === text)
    if (!found)
        throw new Error(
            `button not found: ${text}; have ${buttons(container)
                .map((item) => item.textContent)
                .join(" | ")}`,
        )
    return found
}

function hasButton(container: HTMLElement, text: string): boolean {
    return buttons(container).some((item) => item.textContent === text)
}

function sortButtons(container: HTMLElement): HTMLButtonElement[] {
    return buttons(container).filter((item) => item.textContent === "Sort")
}

describe("gui shell", () => {
    beforeEach(() => {
        ipc.callServer.mockReset()
        ipc.clearInbox.mockReset()
    })

    afterEach(() => {
        vi.restoreAllMocks()
        ipc.callServer.mockReset()
        ipc.clearInbox.mockReset()
    })

    it("provides the Fleet GUI IPC bridge from the plugin entry point", () => {
        // Arrange
        const { host, provided } = bridgeHost()

        // Act
        plugin.main!(host as never)

        // Assert
        expect(provided).toHaveLength(1)
        expect(provided[0].token).toBe(FleetGui)
        expect(Object.keys(provided[0].value).sort()).toEqual(["call", "ensure", "loop", "pause", "resume", "tick"])
    })

    it("forwards ensure through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()
        ipc.callServer.mockResolvedValueOnce({ ok: true })

        // Act
        const result = await bridge.ensure({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "ensure", {})
        expect(result).toEqual({ ok: true })
    })

    it("forwards call method and params through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.call({ root: "/repo", method: "board_tasks", params: { limit: 2 } })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "call", {
            method: "board_tasks",
            params: { limit: 2 },
        })
    })

    it("defaults tick forwarding to force true and no parent", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.tick({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "tick", {
            force: true,
            parent: undefined,
        })
    })

    it("forwards explicit tick force and parent options", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.tick({ root: "/repo", force: false, parent: "ses_parent" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "tick", {
            force: false,
            parent: "ses_parent",
        })
    })

    it("forwards resume through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.resume({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "resume", {})
    })

    it("forwards loop through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.loop({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "loop", {})
    })

    it("pauses without clearing the inbox when no loop session was paused", async () => {
        // Arrange
        const { host, bridge } = providedBridge()
        ipc.callServer.mockResolvedValueOnce({})

        // Act
        const result = await bridge.pause({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "pause", {})
        expect(ipc.clearInbox).not.toHaveBeenCalled()
        expect(result).toEqual({})
    })

    it("clears the paused loop session inbox after a pause", async () => {
        // Arrange
        const { host, bridge } = providedBridge()
        ipc.callServer.mockResolvedValueOnce({ session: "ses_paused" })
        ipc.clearInbox.mockResolvedValueOnce(1)

        // Act
        const result = await bridge.pause({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "pause", {})
        expect(ipc.clearInbox).toHaveBeenCalledWith(host, "ses_paused")
        expect(result).toEqual({ session: "ses_paused" })
    })

    it("logs and swallows an inbox clear failure after a pause", async () => {
        // Arrange
        const { host, bridge } = providedBridge()
        const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined)
        ipc.callServer.mockResolvedValueOnce({ session: "ses_broken" })
        ipc.clearInbox.mockRejectedValueOnce(new Error("inbox down"))

        // Act
        const result = await bridge.pause({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "pause", {})
        expect(ipc.clearInbox).toHaveBeenCalledWith(host, "ses_broken")
        expect(consoleError).toHaveBeenCalledWith("[oc-fleet] cannot clear paused loop inbox: inbox down")
        expect(result).toEqual({ session: "ses_broken" })
    })

    it("registers a panel surface that lists no tab while the board is closed", () => {
        // Arrange
        const harness = createHarness()
        plugin.setup!(harness.setup as never)
        const panel = registration(harness, Panel)

        // Act
        const tabs = panel.list?.({ open: [] })

        // Assert
        expect(tabs).toEqual([])
    })

    it("registers a panel surface that lists the board tab while the board is open", () => {
        // Arrange
        const harness = createHarness()
        plugin.setup!(harness.setup as never)
        const panel = registration(harness, Panel)

        // Act
        const tabs = panel.list?.({ open: ["board"] })

        // Assert
        expect(tabs).toEqual([{ id: "board", title: "panel.title", closable: "hover" }])
    })

    it("registers the command, menu item, and titlebar surfaces with their titles", () => {
        // Arrange
        const harness = createHarness()

        // Act
        plugin.setup!(harness.setup as never)

        // Assert
        expect(registration(harness, Command).title).toBe("command.open")
        expect(registration(harness, MenuItem).title).toBe("panel.title")
        expect(registration(harness, TitlebarItem).title).toBe("command.open")
    })

    it("keeps the native side panel usable for a session whose workspace has no board", async () => {
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: false } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const commands = harness.registrations
            .filter((item) => item.token === Command)
            .map((item) => item.factory() as { id: string; run: () => unknown })
        const open = commands.find((item) => item.id === "open")!

        open.run()
        await flush()

        expect(harness.layout.open).not.toHaveBeenCalled()
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.layout.close).not.toHaveBeenCalled()
        expect(harness.toasts.at(-1)?.description).toBe("board.notInitializedDetail")
    })

    it("opens the board as a popup for an Inbox-routed session with no shell tab", async () => {
        // Arrange: Inbox routes the session without a shell tab, so the host
        // would drop every side-region write.
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.tabList.mockReturnValue([{ key: "tab-other", session: { id: "ses_other", server: { id: "srv_1" } } }])
        plugin.setup!(harness.setup as never)
        const commands = harness.registrations
            .filter((item) => item.token === Command)
            .map((item) => item.factory() as { id: string; run: () => unknown })
        const open = commands.find((item) => item.id === "open")!

        // Act
        open.run()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.layout.open).not.toHaveBeenCalled()
        expect(harness.handles).toHaveLength(1)
        const opened = harness.handles[0]
        const mounted = mount(() => opened.render(opened.handle))
        try {
            await flush()
            expect(mounted.container.textContent).toContain("Fleet board")
            expect(mounted.container.textContent).toContain("T-0001")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the board as a popup in a narrow window even with a matching shell tab", async () => {
        // Collaboration test: below 768px the host does not mount the side
        // region, and the board has no mobile panel view, so a shell tab alone
        // would still send the open to a hidden side panel.
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.layout.narrow.mockReturnValue(true)
        plugin.setup!(harness.setup as never)
        const open = commandRegistration(harness, "open")

        // Act
        open.run()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.layout.open).not.toHaveBeenCalled()
        expect(harness.handles).toHaveLength(1)
    })

    it("opens the Inbox board from the titlebar item without a shell tab", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.tabList.mockReturnValue([])
        plugin.setup!(harness.setup as never)

        // Act
        await registration(harness, TitlebarItem).run!()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.handles).toHaveLength(1)
    })

    it("keeps the Inbox board in a popup when the view toggle cannot use a side region", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.tabList.mockReturnValue([])
        harness.view.value = { mode: "popup" }
        plugin.setup!(harness.setup as never)
        const commands = harness.registrations
            .filter((item) => item.token === Command)
            .map((item) => item.factory() as { id: string; run: () => unknown })
        const view = commands.find((item) => item.id === "view")!

        // Act
        view.run()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.handles).toHaveLength(1)
        expect(harness.toasts.at(-1)?.description).toBe("board.popupLayout")
    })

    it("clears a stored board tab when the board is opened in a workspace without one", async () => {
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: false } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.layout.stored.mockReturnValue(["board"])
        plugin.setup!(harness.setup as never)
        const commands = harness.registrations
            .filter((item) => item.token === Command)
            .map((item) => item.factory() as { id: string; run: () => unknown })
        const open = commands.find((item) => item.id === "open")!

        open.run()
        await flush()

        expect(harness.layout.close).toHaveBeenCalledWith("oc-fleet:board", session())
        expect(harness.layout.open).not.toHaveBeenCalled()
    })

    it("clears a stored board tab from a session whose workspace has no board", async () => {
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: false } }) })
        const open = { id: "S-open", location: { directory: "/repo" } }
        harness.setup.sessions.list.mockReturnValue([open])
        harness.layout.stored.mockReturnValue(["board"])
        plugin.setup!(harness.setup as never)

        await flush()

        expect(harness.layout.close).toHaveBeenCalledWith("oc-fleet:board", open)
    })

    it("keeps a stored board tab when the workspace has a board", async () => {
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.list.mockReturnValue([{ id: "S-open", location: { directory: "/repo" } }])
        harness.layout.stored.mockReturnValue(["board"])
        plugin.setup!(harness.setup as never)

        await flush()

        expect(harness.layout.close).not.toHaveBeenCalled()
    })

    it("does not ask for board presence when no board tab is stored", async () => {
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: false } }) })
        harness.setup.sessions.list.mockReturnValue([
            { id: "S-unrouted" },
            { id: "S-open", location: { directory: "/repo" } },
        ])
        plugin.setup!(harness.setup as never)

        await flush()

        expect(harness.bridge.call).not.toHaveBeenCalledWith(expect.objectContaining({ method: "ensure" }))
    })

    it("renders the side panel board from the registered panel", async () => {
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }),
        })
        plugin.setup!(harness.setup as never)
        const panel = registration(harness, Panel)
        const mounted = mount(() => panel.render!({ session: session() }))
        try {
            await flush()
            expect(mounted.container.textContent).toContain("Fleet board")
            expect(mounted.container.textContent).toContain("1 ready")
            expect(mounted.container.textContent).toContain("T-0001")
            button(mounted.container, "board.viewPopup").click()
            await flush()
            expect(harness.handles).toHaveLength(1)
        } finally {
            mounted.dispose()
        }
    })

    it("resets the board read models when the mounted session directory changes", async () => {
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: (input) => {
                const root = (input as { root?: string }).root
                return {
                    result: [
                        boardTask({
                            id: root === "/repo-2" ? "T-0002" : "T-0001",
                            title: root === "/repo-2" ? "Beta" : "Alpha",
                        }),
                    ],
                }
            },
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })
        const [target, setTarget] = createSignal(session())
        const mounted = mount(() => <Board ctx={harness.shell} session={target()} />)
        try {
            await flush()
            expect(mounted.container.textContent).toContain("T-0001")

            setTarget(session({ directory: "/repo-2", id: "ses_other" }))
            await flush()

            expect(mounted.container.textContent).toContain("T-0002")
            expect(mounted.container.textContent).not.toContain("T-0001")
            expect(harness.bridge.call).toHaveBeenCalledWith({ root: "/repo-2", method: "ensure", params: {} })
        } finally {
            mounted.dispose()
        }
    })

    it("renders the missing-board notice and recovers from refresh errors", async () => {
        let ensure: Record<string, unknown> = { ok: true, initialized: false }
        let failBoard = false
        const harness = createHarness({
            ensure: () => ({ result: ensure }),
            board_tasks: () => {
                if (failBoard) throw new Error("board exploded")
                return { result: [] }
            },
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })

        const missing = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            expect(missing.container.textContent).toContain("board.notInitialized")
            expect(missing.container.textContent).toContain("board.notInitializedWorkspace: /repo")
            expect(missing.container.textContent).toContain("board.notInitializedDetail")
        } finally {
            missing.dispose()
        }

        ensure = { ok: true, initialized: true }
        failBoard = true
        const broken = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            expect(broken.container.textContent).toContain("board exploded")
            failBoard = false
            button(broken.container, "board.retry").click()
            await flush()
            expect(broken.container.textContent).not.toContain("board exploded")
            expect(broken.container.textContent).toContain("board.noTasks")
        } finally {
            broken.dispose()
        }
    })

    it("animates the loading spinner and reports background poll failures", async () => {
        vi.useFakeTimers()
        try {
            const pending = createHarness({ ensure: () => new Promise(() => undefined) })
            const loading = mount(() => <Board ctx={pending.shell} session={session()} />)
            try {
                await flush()
                expect(loading.container.textContent).toContain("⠋")
                await vi.advanceTimersByTimeAsync(120)
                expect(loading.container.textContent).toContain("⠙")
            } finally {
                loading.dispose()
            }

            let failBoard = false
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => {
                    if (failBoard) throw new Error("background down")
                    return { result: [boardTask()] }
                },
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined)
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                failBoard = true
                await vi.advanceTimersByTimeAsync(3000)
                await flush()
                expect(consoleError).toHaveBeenCalledWith("[oc-fleet] background refresh failed: background down")
            } finally {
                mounted.dispose()
                consoleError.mockRestore()
            }
        } finally {
            vi.useRealTimers()
        }
    })

    it("opens a board card into the task detail panel", async () => {
        const detail = taskDetail({ acceptance: "Done when" })
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: [boardTask({ id: "T-0001", title: "Alpha" })] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
            show: () => ({ result: detail }),
        })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            clickableCard(mounted.container, "Alpha").click()
            await flush()
            expect(harness.bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "show",
                params: { id: "T-0001", reviews: true },
            })
            expect(mounted.container.textContent).toContain("Acceptance criteria")
            expect(mounted.container.textContent).toContain("Done when")
        } finally {
            mounted.dispose()
        }
    })

    describe("gui rules panel rendering (state-based render tests)", () => {
        function panelView(
            harness: ReturnType<typeof createHarness>,
            rules: ProjectRule[] = [],
            loading = false,
            error: string | null = null,
        ) {
            return () => (
                <RulesPanel
                    ctx={harness.shell}
                    rules={rules}
                    loading={loading}
                    error={error}
                    onClose={() => {}}
                    onRefresh={() => {}}
                    onAdd={() => {}}
                    onArchive={() => {}}
                    onOpenTask={() => {}}
                />
            )
        }

        it("renders the empty rules state", () => {
            // Arrange
            const harness = createHarness()
            const view = panelView(harness)

            // Act
            const mounted = mount(view)
            try {
                // Assert
                expect(mounted.container.textContent).toContain("No project rules recorded")
            } finally {
                mounted.dispose()
            }
        })

        it("renders the rules error and loading states", () => {
            // Arrange
            const harness = createHarness()
            const view = panelView(harness, [], true, "rules exploded")

            // Act
            const mounted = mount(view)
            try {
                // Assert
                expect(mounted.container.textContent).toContain("rules exploded")
                expect(mounted.container.textContent).toContain("Loading rules…")
            } finally {
                mounted.dispose()
            }
        })

        it("renders populated must and should rule fields", () => {
            // Arrange
            const harness = createHarness()
            const must = projectRule({
                source_task: "T-0001",
                prevention_task: "T-0002",
                check: "npm test",
            })
            const should = projectRule({
                id: "R-0002",
                severity: "should",
                kind: "policy",
                enforcement: "review",
                scope: [],
                active: false,
                check: undefined,
                source_task: undefined,
                prevention_task: undefined,
            })
            const view = panelView(harness, [must, should])

            // Act
            const mounted = mount(view)
            try {
                // Assert
                expect(mounted.container.textContent).toContain("2 active")
                expect(mounted.container.textContent).toContain("must")
                expect(mounted.container.textContent).toContain("should")
                expect(mounted.container.textContent).toContain("archived")
                expect(mounted.container.textContent).toContain("repo-wide")
                expect(mounted.container.textContent).toContain("check: npm test")
                expect(mounted.container.textContent).toContain("from T-0001")
                expect(mounted.container.textContent).toContain("prevention T-0002")
            } finally {
                mounted.dispose()
            }
        })
    })

    describe("gui rules panel actions (collaboration tests)", () => {
        function mountPanel() {
            const harness = createHarness()
            const calls = {
                close: vi.fn(),
                refresh: vi.fn(),
                add: vi.fn(),
                archive: vi.fn(),
                openTask: vi.fn(),
            }
            const rule = projectRule({ source_task: "T-0001", prevention_task: "T-0002" })
            const mounted = mount(() => (
                <RulesPanel
                    ctx={harness.shell}
                    rules={[rule]}
                    loading={false}
                    error={null}
                    onClose={calls.close}
                    onRefresh={calls.refresh}
                    onAdd={calls.add}
                    onArchive={calls.archive}
                    onOpenTask={calls.openTask}
                />
            ))
            return { harness, calls, rule, mounted }
        }

        it("refreshes rules from the panel refresh control", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            try {
                // Act
                button(mounted.container, "Refresh").click()

                // Assert
                expect(calls.refresh).toHaveBeenCalledTimes(1)
            } finally {
                mounted.dispose()
            }
        })

        it("adds a rule from the panel add control", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            try {
                // Act
                button(mounted.container, "Add rule").click()

                // Assert
                expect(calls.add).toHaveBeenCalledTimes(1)
            } finally {
                mounted.dispose()
            }
        })

        it("closes the rules panel from its close control", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            try {
                // Act
                button(mounted.container, "Close").click()

                // Assert
                expect(calls.close).toHaveBeenCalledTimes(1)
            } finally {
                mounted.dispose()
            }
        })

        it("keeps the rules panel open when its panel body is clicked", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            const backdrop = mounted.container.firstElementChild as HTMLElement
            const panel = backdrop.firstElementChild as HTMLElement
            try {
                // Act
                panel.click()

                // Assert
                expect(calls.close).not.toHaveBeenCalled()
            } finally {
                mounted.dispose()
            }
        })

        it("closes the rules panel from the backdrop", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            const backdrop = mounted.container.firstElementChild as HTMLElement
            try {
                // Act
                backdrop.click()

                // Assert
                expect(calls.close).toHaveBeenCalledTimes(1)
            } finally {
                mounted.dispose()
            }
        })

        it("archives a rule from its archive control", () => {
            // Arrange
            const { calls, rule, mounted } = mountPanel()
            try {
                // Act
                button(mounted.container, "Archive").click()

                // Assert
                expect(calls.archive).toHaveBeenCalledWith(rule)
            } finally {
                mounted.dispose()
            }
        })

        it("opens the source task from a rule link", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            try {
                // Act
                divByText(mounted.container, "from T-0001").click()

                // Assert
                expect(calls.openTask).toHaveBeenCalledWith("T-0001")
            } finally {
                mounted.dispose()
            }
        })

        it("opens the prevention task from a rule link", () => {
            // Arrange
            const { calls, mounted } = mountPanel()
            try {
                // Act
                divByText(mounted.container, "prevention T-0002").click()

                // Assert
                expect(calls.openTask).toHaveBeenCalledWith("T-0002")
            } finally {
                mounted.dispose()
            }
        })
    })

    describe("gui board rules interactions (collaboration tests)", () => {
        function rulesHarness() {
            const rule = projectRule({ source_task: "T-0001", prevention_task: "T-0000" })
            const alpha = taskDetail({
                id: "T-0001",
                title: "Alpha",
                status: "blocked",
                blocked_reason: "waiting",
                acceptance: "Done when",
            })
            return createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({
                    result: [boardTask({ id: "T-0001", title: "Alpha", status: "blocked" })],
                }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                rules: () => ({ result: { count: 1, rules: [rule], markdown: "" } }),
                rule_archive: () => ({ result: {} }),
                rule_add: () => ({ result: rule }),
                show: () => ({ result: alpha }),
            })
        }

        async function mountOpenRules() {
            const harness = rulesHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            await flush()
            button(mounted.container, "board.rules").click()
            await flush()
            return { harness, mounted }
        }

        it("opens the project rules panel from the board rules control", async () => {
            // Arrange
            const harness = rulesHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()

                // Act
                button(mounted.container, "board.rules").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("Project rules")
                expect(mounted.container.textContent).toContain("R-0001")
            } finally {
                mounted.dispose()
            }
        })

        it("refreshes rules from the open board rules panel", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenRules()
            try {
                harness.bridge.call.mockClear()

                // Act
                button(mounted.container, "Refresh").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "rules",
                    params: { include_inactive: false },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("adds a rule from the open board rules panel", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenRules()
            harness.dialogs.prompt
                .mockResolvedValueOnce("Rule title")
                .mockResolvedValueOnce("Rule text")
                .mockResolvedValueOnce("plugin/src")
                .mockResolvedValueOnce("npm test")
            harness.dialogs.select.mockResolvedValueOnce("must").mockResolvedValueOnce("requirement")
            try {
                // Act
                button(mounted.container, "Add rule").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "rule_add",
                    params: {
                        title: "Rule title",
                        text: "Rule text",
                        severity: "must",
                        kind: "requirement",
                        scope: "plugin/src",
                        check: "npm test",
                        enforcement: "command",
                        source: "user",
                    },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("archives a rule from the open board rules panel", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenRules()
            harness.dialogs.confirm.mockResolvedValueOnce(true)
            try {
                // Act
                button(mounted.container, "Archive").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "rule_archive",
                    params: { id: "R-0001" },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("opens the rule source task from the board rules panel", async () => {
            // Arrange
            const { mounted } = await mountOpenRules()
            try {
                // Act
                divByText(mounted.container, "from T-0001").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).not.toContain("Project rules")
                expect(mounted.container.textContent).toContain("Blocked: waiting")
            } finally {
                mounted.dispose()
            }
        })
    })

    describe("gui board task detail interactions (collaboration tests)", () => {
        function detailHarness() {
            const alpha = taskDetail({
                id: "T-0001",
                title: "Alpha",
                status: "blocked",
                blocked_reason: "waiting",
                acceptance: "Done when",
                deps: ["T-0000"],
                children: [{ id: "T-0002", title: "Child", status: "ready" }],
            })
            const dependency = taskDetail({ id: "T-0000", title: "Dependency", status: "done" })
            const child = taskDetail({ id: "T-0002", title: "Child", status: "ready" })
            return createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({
                    result: [boardTask({ id: "T-0001", title: "Alpha", status: "blocked" })],
                }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                list: () => ({ result: [boardTask({ id: "T-0001", title: "Alpha", status: "blocked" })] }),
                show: (input) => {
                    const params = (input as { params?: Record<string, unknown> }).params
                    return {
                        result: params?.id === "T-0000" ? dependency : params?.id === "T-0002" ? child : alpha,
                    }
                },
            })
        }

        async function mountOpenDetail() {
            const harness = detailHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            await flush()
            clickableCard(mounted.container, "Alpha").click()
            await flush()
            return { harness, mounted }
        }

        async function mountBoard() {
            const harness = detailHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            await flush()
            return { harness, mounted }
        }

        it("opens a dependency task from the task detail dependency link", async () => {
            // Arrange
            const { mounted } = await mountOpenDetail()
            try {
                // Act
                clickableCard(mounted.container, "unknown").click()
                await flush()

                // Assert
                expect(hasButton(mounted.container, "← Back")).toBe(true)
                expect(mounted.container.textContent).toContain("Dependency")
            } finally {
                mounted.dispose()
            }
        })

        it("returns to a task from the detail trail breadcrumb", async () => {
            // Arrange
            const { mounted } = await mountOpenDetail()
            clickableCard(mounted.container, "unknown").click()
            await flush()
            const breadcrumb = divByText(
                mounted.container,
                "T-0001",
                (element) => element.style.textDecoration === "underline",
            )
            try {
                // Act
                breadcrumb.click()
                await flush()

                // Assert
                expect(hasButton(mounted.container, "← Back")).toBe(false)
                expect(mounted.container.textContent).toContain("Blocked: waiting")
            } finally {
                mounted.dispose()
            }
        })

        it("returns to the previous task from the detail back control", async () => {
            // Arrange
            const { mounted } = await mountOpenDetail()
            clickableCard(mounted.container, "unknown").click()
            await flush()
            try {
                // Act
                button(mounted.container, "← Back").click()
                await flush()

                // Assert
                expect(hasButton(mounted.container, "← Back")).toBe(false)
                expect(mounted.container.textContent).toContain("Blocked: waiting")
            } finally {
                mounted.dispose()
            }
        })

        it("opens a child task from the task detail children link", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenDetail()
            try {
                // Act
                clickableCard(mounted.container, "Child").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "show",
                    params: { id: "T-0002", reviews: true },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("refreshes the open task detail from its refresh control", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenDetail()
            harness.bridge.call.mockClear()
            try {
                // Act
                button(mounted.container, "Refresh").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "show",
                    params: { id: "T-0001", reviews: true },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("closes the task detail from its close control", async () => {
            // Arrange
            const { mounted } = await mountOpenDetail()
            try {
                // Act
                button(mounted.container, "Close").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).not.toContain("Acceptance criteria")
            } finally {
                mounted.dispose()
            }
        })

        it("shows a task from the board task action picker", async () => {
            // Arrange
            const { harness, mounted } = await mountBoard()
            harness.dialogs.select.mockResolvedValueOnce("T-0001").mockResolvedValueOnce("show")
            try {
                // Act
                button(mounted.container, "Task actions").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("Acceptance criteria")
            } finally {
                mounted.dispose()
            }
        })

        it("unblocks a task from the board task action picker", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenDetail()
            harness.dialogs.select.mockResolvedValueOnce("T-0001").mockResolvedValueOnce("unblock")
            harness.dialogs.confirm.mockResolvedValueOnce(true)
            try {
                // Act
                button(mounted.container, "Task actions").click()
                await flush()

                // Assert
                expect(harness.bridge.call).toHaveBeenCalledWith({
                    root: "/repo",
                    method: "unblock",
                    params: { id: "T-0001" },
                })
            } finally {
                mounted.dispose()
            }
        })

        it("closes the task detail when its task actions control opens the picker", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenDetail()
            harness.dialogs.select.mockResolvedValueOnce(undefined)
            const detailActions = buttons(mounted.container)
                .filter((item) => item.textContent === "Task actions")
                .at(-1)!
            try {
                // Act
                detailActions.click()
                await flush()

                // Assert
                expect(mounted.container.textContent).not.toContain("Acceptance criteria")
            } finally {
                mounted.dispose()
            }
        })

        it("ignores a task actions control whose detail has already closed", async () => {
            // Arrange
            const { harness, mounted } = await mountOpenDetail()
            harness.dialogs.select.mockResolvedValueOnce(undefined)
            const detailActions = buttons(mounted.container)
                .filter((item) => item.textContent === "Task actions")
                .at(-1)!
            detailActions.click()
            await flush()
            harness.bridge.call.mockClear()
            try {
                // Act
                invokeButton(detailActions)
                await flush()

                // Assert
                expect(harness.bridge.call).not.toHaveBeenCalled()
            } finally {
                mounted.dispose()
            }
        })

        it("alerts when fleet actions run without a selected task", async () => {
            // Arrange
            const { harness, mounted } = await mountBoard()
            harness.dialogs.select.mockResolvedValueOnce("task")
            try {
                // Act
                button(mounted.container, "Fleet actions").click()
                await flush()

                // Assert
                expect(harness.dialogs.alert).toHaveBeenCalledWith({
                    title: "Fleet actions",
                    description: "Select a task first.",
                })
            } finally {
                mounted.dispose()
            }
        })

        it("confirms before blocking a task from the board task action picker", async () => {
            // Arrange
            const { harness, mounted } = await mountBoard()
            harness.dialogs.select.mockResolvedValueOnce("T-0001").mockResolvedValueOnce("block")
            harness.dialogs.prompt.mockResolvedValueOnce("stuck")
            harness.dialogs.confirm.mockResolvedValueOnce(false)
            try {
                // Act
                button(mounted.container, "Task actions").click()
                await flush()

                // Assert
                expect(harness.dialogs.confirm).toHaveBeenCalled()
            } finally {
                mounted.dispose()
            }
        })
    })

    it("renders task detail loading, error, and empty states", async () => {
        const harness = createHarness()
        const calls = {
            close: vi.fn(),
            refresh: vi.fn(),
            back: vi.fn(),
            trail: vi.fn(),
            actions: vi.fn(),
            openTask: vi.fn(),
        }
        const [task, setTask] = createSignal<TaskDetail | null>(null)
        const [loading, setLoading] = createSignal(true)
        const [error] = createSignal<string | null>("detail exploded")
        const [canBack] = createSignal(false)
        const [trail] = createSignal<TaskLink[]>([])
        const mounted = mount(() => (
            <TaskDetailPanel
                ctx={harness.shell}
                id="T-0001"
                task={task()}
                loading={loading()}
                error={error()}
                onClose={calls.close}
                onRefresh={calls.refresh}
                onBack={calls.back}
                canBack={canBack()}
                trail={trail()}
                onTrail={calls.trail}
                childTasks={[]}
                dependencyTasks={[]}
                onActions={calls.actions}
                onOpenTask={calls.openTask}
            />
        ))
        try {
            expect(mounted.container.textContent).toContain("Loading task…")
            expect(mounted.container.textContent).toContain("Loading task details…")
            expect(mounted.container.textContent).toContain("detail exploded")
            expect(button(mounted.container, "Task actions").disabled).toBe(true)
            expect(hasButton(mounted.container, "← Back")).toBe(false)

            button(mounted.container, "Close").click()
            button(mounted.container, "Refresh").click()
            expect(calls.close).toHaveBeenCalled()
            expect(calls.refresh).toHaveBeenCalled()
            invokeButton(button(mounted.container, "Task actions"))
            expect(calls.actions).toHaveBeenCalled()

            setLoading(false)
            await flush()
            expect(mounted.container.textContent).not.toContain("Loading task details…")

            setTask(taskDetail({ title: "Loaded", acceptance: "done" }))
            await flush()
            expect(mounted.container.textContent).toContain("Loaded")
            expect(mounted.container.textContent).toContain("done")
            expect(button(mounted.container, "Task actions").disabled).toBe(false)

            setTask(null)
            await flush()
            expect(mounted.container.textContent).toContain("Loading task…")
        } finally {
            mounted.dispose()
        }
    })

    it("renders every task detail section, state, and action", async () => {
        const harness = createHarness()
        const calls = {
            close: vi.fn(),
            refresh: vi.fn(),
            back: vi.fn(),
            trail: vi.fn(),
            actions: vi.fn(),
            openTask: vi.fn(),
        }
        const full = taskDetail({
            status: "blocked",
            blocked_reason: "waiting",
            parent_id: "T-0000",
            verify_required: true,
            verified: false,
            acceptance: "done when",
            checkpoint: "next step",
            body: "# One\n## Two\n### Three\n- bullet\n```\ncode line\n```\nplain paragraph",
            deps: ["T-0000"],
            children: [{ id: "T-0002", title: "Child", status: "ready" }],
            reviews: [
                {
                    id: 1,
                    at: "2026-01-01T00:00:00Z",
                    model_family: "primary",
                    verdict: "APPROVE",
                    summary: "",
                    findings: "",
                },
                {
                    id: 2,
                    at: "2026-01-01T00:00:00Z",
                    model_family: "secondary",
                    verdict: "BLOCK",
                    summary: "needs work",
                    findings: "file.ts:1",
                },
            ],
            verifications: [
                { id: 1, at: "2026-01-01T00:00:00Z", status: "PASS", evidence: "" },
                { id: 2, at: "2026-01-01T00:00:00Z", status: "FAIL", evidence: "failure log" },
            ],
            events: [
                { id: 1, at: "2026-01-01T00:00:00Z", kind: "created" },
                { id: 2, at: "2026-01-01T00:00:00Z", kind: "updated", actor: "worker", data: {} },
                {
                    id: 3,
                    at: "2026-01-01T00:00:00Z",
                    kind: "moved",
                    actor: "worker",
                    data: { from: "ready" },
                },
            ],
            sync_reference: "#42",
            delivery: {
                pull_request_number: 42,
                url: "https://example.test/pr/42",
                checks_total: 2,
                checks_passing: 2,
                checks_state: "green",
                review_state: "approved",
                mergeable: "clean",
                merged: false,
                base_branch: "fleet/T-0000",
                stack_parent_id: "T-0000",
                stack_order: 2,
            },
        })
        const [task, setTask] = createSignal<TaskDetail | null>(full)
        const [trail, setTrail] = createSignal<TaskLink[]>([
            link({ id: "T-0000", title: "Dependency" }),
            link({ id: "T-0001", title: "Alpha", status: "blocked" }),
        ])
        const [canBack, setCanBack] = createSignal(true)
        const [dependencies, setDependencies] = createSignal<TaskLink[]>([link({ id: "T-0000", title: "Dependency" })])
        const [children, setChildren] = createSignal<TaskLink[]>([link({ id: "T-0002", title: "Child" })])
        const [loading, setLoading] = createSignal(false)
        const mounted = mount(() => (
            <TaskDetailPanel
                ctx={harness.shell}
                id="T-0001"
                task={task()}
                loading={loading()}
                error={null}
                onClose={calls.close}
                onRefresh={calls.refresh}
                onBack={calls.back}
                canBack={canBack()}
                trail={trail()}
                onTrail={calls.trail}
                childTasks={children()}
                dependencyTasks={dependencies()}
                onActions={calls.actions}
                onOpenTask={calls.openTask}
            />
        ))
        try {
            expect(mounted.container.textContent).toContain("Blocked: waiting")
            expect(mounted.container.textContent).toContain("verification required")
            expect(mounted.container.textContent).toContain("1/2 approvals")
            expect(mounted.container.textContent).toContain("Acceptance criteria")
            expect(mounted.container.textContent).toContain("Checkpoint")
            expect(mounted.container.textContent).toContain("One")
            expect(mounted.container.textContent).toContain("Two")
            expect(mounted.container.textContent).toContain("Three")
            expect(mounted.container.textContent).toContain("• bullet")
            expect(mounted.container.textContent).toContain("code line")
            expect(mounted.container.textContent).toContain("plain paragraph")
            expect(mounted.container.textContent).toContain("Dependencies (1)")
            expect(mounted.container.textContent).toContain("Children (1)")
            expect(mounted.container.textContent).toContain("needs work")
            expect(mounted.container.textContent).toContain("file.ts:1")
            expect(mounted.container.textContent).toContain("PASS")
            expect(mounted.container.textContent).toContain("FAIL")
            expect(mounted.container.textContent).toContain("failure log")
            expect(mounted.container.textContent).toContain("Remote sync")
            expect(mounted.container.textContent).toContain("#42")
            expect(mounted.container.textContent).toContain("Delivery")
            expect(mounted.container.textContent).toContain("base fleet/T-0000 · stack T-0000 #2")
            expect(mounted.container.textContent).toContain("Activity")
            expect(mounted.container.textContent).toContain("system")
            expect(mounted.container.textContent).toContain("worker")
            expect(mounted.container.textContent).toContain("Raw task record")

            button(mounted.container, "← Back").click()
            button(mounted.container, "Refresh").click()
            expect(calls.back).toHaveBeenCalled()
            expect(calls.refresh).toHaveBeenCalled()

            divByText(mounted.container, "T-0000", (element) => element.style.textDecoration === "underline").click()
            expect(calls.trail).toHaveBeenCalledWith("T-0000", 0)

            const openTaskCalls = calls.openTask.mock.calls.length
            const parentLink = [...mounted.container.querySelectorAll<HTMLElement>("div")]
                .filter((element) => element.textContent === "T-0000" && element.style.textDecoration === "underline")
                .at(-1)!
            parentLink.click()
            expect(calls.openTask).toHaveBeenCalledWith("T-0000")
            clickableCard(mounted.container, "Dependency").click()
            clickableCard(mounted.container, "Child").click()
            expect(calls.openTask).toHaveBeenCalledTimes(openTaskCalls + 3)

            button(mounted.container, "Task actions").click()
            button(mounted.container, "Close").click()
            expect(calls.actions).toHaveBeenCalled()
            expect(calls.close).toHaveBeenCalled()

            setTask(
                taskDetail({
                    parent_id: "T-0001",
                    status: "cancelled",
                    blocked_reason: "obsolete",
                    verify_required: true,
                    verified: true,
                    acceptance: " ",
                    checkpoint: "",
                }),
            )
            await flush()
            expect(mounted.container.textContent).toContain("Cancelled: obsolete")
            expect(mounted.container.textContent).toContain("verified")
            const before = calls.openTask.mock.calls.length
            const parentValue = [...mounted.container.querySelectorAll<HTMLElement>("div")].find(
                (element) => element.textContent === "T-0001" && element.style.textDecoration === "",
            )
            parentValue?.click()
            expect(calls.openTask).toHaveBeenCalledTimes(before)

            setTask(
                taskDetail({
                    status: "cancelled",
                    blocked_reason: "obsolete",
                    verify_required: false,
                    body: undefined,
                    acceptance: undefined,
                    checkpoint: undefined,
                    deps: [],
                    children: undefined,
                    reviews: undefined,
                    verifications: undefined,
                    events: undefined,
                    delivery: undefined,
                    sync_reference: undefined,
                }),
            )
            setDependencies([])
            setChildren([])
            await flush()
            expect(mounted.container.textContent).toContain("No dependencies.")
            expect(mounted.container.textContent).toContain("No children.")
            expect(mounted.container.textContent).toContain("No reviews recorded.")
            expect(mounted.container.textContent).toContain("No verification recorded.")
            expect(mounted.container.textContent).toContain("No activity recorded.")
            expect(mounted.container.textContent).toContain("—")

            setTrail([link({ id: "T-0001" })])
            setCanBack(false)
            await flush()
            expect(hasButton(mounted.container, "← Back")).toBe(false)

            setLoading(true)
            await flush()
            expect(button(mounted.container, "Refresh").dataset.busy).toBe("true")

            setTask(null)
            setLoading(false)
            await flush()
            expect(mounted.container.textContent).toContain("Loading task…")
            expect(mounted.container.textContent).not.toContain("Raw task record")
        } finally {
            mounted.dispose()
        }
    })

    it("reads nullable task collections when a render pass clears them", () => {
        const harness = createHarness()
        const calls = {
            close: vi.fn(),
            refresh: vi.fn(),
            back: vi.fn(),
            trail: vi.fn(),
            actions: vi.fn(),
            openTask: vi.fn(),
        }
        let bodyReads = 0
        let reviewReads = 0
        let verificationReads = 0
        let eventReads = 0
        const base = taskDetail({
            status: "blocked",
            blocked_reason: "waiting",
            acceptance: "acceptance",
            checkpoint: "checkpoint",
            reviews: [
                {
                    id: 1,
                    at: "2026-01-01T00:00:00Z",
                    model_family: "primary",
                    verdict: "APPROVE",
                    summary: "summary",
                    findings: "",
                },
            ],
            verifications: [{ id: 1, at: "2026-01-01T00:00:00Z", status: "PASS", evidence: "" }],
            events: [{ id: 1, at: "2026-01-01T00:00:00Z", kind: "created", actor: "worker" }],
        })
        const guarded: TaskDetail = {
            ...base,
            get body() {
                bodyReads += 1
                return bodyReads === 1 ? "# Body" : undefined
            },
            get reviews() {
                reviewReads += 1
                return reviewReads === 1 ? base.reviews : undefined
            },
            get verifications() {
                verificationReads += 1
                return verificationReads === 1 ? base.verifications : undefined
            },
            get events() {
                eventReads += 1
                return eventReads === 1 ? base.events : undefined
            },
        }
        const mounted = mount(() => (
            <TaskDetailPanel
                ctx={harness.shell}
                id="T-0001"
                task={guarded}
                loading={false}
                error={null}
                onClose={calls.close}
                onRefresh={calls.refresh}
                onBack={calls.back}
                canBack={false}
                trail={[]}
                onTrail={calls.trail}
                childTasks={[]}
                dependencyTasks={[]}
                onActions={calls.actions}
                onOpenTask={calls.openTask}
            />
        ))
        try {
            expect(mounted.container.textContent).toContain("Blocked: waiting")
            expect(mounted.container.textContent).toContain("Acceptance criteria")
            expect(mounted.container.textContent).toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("guards detail metadata when the task clears during a render pass", () => {
        const harness = createHarness()
        const calls = {
            close: vi.fn(),
            refresh: vi.fn(),
            back: vi.fn(),
            trail: vi.fn(),
            actions: vi.fn(),
            openTask: vi.fn(),
        }
        let blockedReads = 0
        let clearTask = false
        const base = taskDetail({ status: "blocked", blocked_reason: "waiting" })
        const guarded: TaskDetail = {
            ...base,
            get blocked_reason() {
                blockedReads += 1
                if (blockedReads === 2) clearTask = true
                return "waiting"
            },
        }
        const props = {
            ctx: harness.shell,
            id: "T-0001",
            get task() {
                if (clearTask) {
                    clearTask = false
                    return null
                }
                return guarded
            },
            loading: false,
            error: null,
            onClose: calls.close,
            onRefresh: calls.refresh,
            onBack: calls.back,
            canBack: false,
            trail: [],
            onTrail: calls.trail,
            childTasks: [],
            dependencyTasks: [],
            onActions: calls.actions,
            onOpenTask: calls.openTask,
        }
        const mounted = mount(() => TaskDetailPanel(props))
        try {
            expect(mounted.container.textContent).toContain("Blocked: waiting")
            expect(blockedReads).toBeGreaterThanOrEqual(2)
        } finally {
            mounted.dispose()
        }
    })
})

// Collaboration tests for the setup commands and shell surfaces: each test
// drives one registered setup action through the fake shell, bridge, and dialog
// ports, or mounts the registered popup as a thin shell smoke.
describe("gui setup actions (collaboration tests)", () => {
    it("opens the board side panel when the open command runs", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const open = commandRegistration(harness, "open")

        // Act
        open.run()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).toHaveBeenCalledTimes(1)
        expect(harness.layout.open).toHaveBeenCalledWith("oc-fleet:board", session())
    })

    it("opens the popup board from the view command and mounts the Fleet board dialog", async () => {
        // Arrange
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const view = commandRegistration(harness, "view")

        // Act
        view.run()
        await flush()

        // Assert
        expect(harness.handles).toHaveLength(1)
        expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens as a popup.")
        const opened = harness.handles[0]
        const mounted = mount(() => opened.render(opened.handle))
        try {
            await flush()
            expect(mounted.container.textContent).toContain("Fleet board")
        } finally {
            mounted.dispose()
        }
    })

    it("switches the board to the side panel when the view command runs from popup mode", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.view.value = { mode: "popup" }
        harness.layout.side.opened.mockReturnValue(true)
        plugin.setup!(harness.setup as never)
        const view = commandRegistration(harness, "view")

        // Act
        view.run()
        await flush()

        // Assert
        expect(harness.layout.side.toggle).not.toHaveBeenCalled()
        expect(harness.layout.open).toHaveBeenCalledWith("oc-fleet:board", session())
        expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens in the side panel.")
    })

    it("runs a tick for the current session when the run command runs", async () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const run = commandRegistration(harness, "run")

        // Act
        await run.run()

        // Assert
        expect(harness.bridge.tick).toHaveBeenCalledWith({ root: "/repo", force: true, parent: "ses_current" })
    })

    it("opens the loop session tab when the loop command runs", async () => {
        // Arrange
        const harness = createHarness({ loop: () => loopInfo({ session: "ses_loop" }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const loop = commandRegistration(harness, "loop")

        // Act
        await loop.run()

        // Assert
        expect(harness.tabs).toEqual([{ server: "srv_1", id: "ses_loop" }])
    })

    it("pauses auto ticks when the pause command runs", async () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const pause = commandRegistration(harness, "pause")

        // Act
        await pause.run()

        // Assert
        expect(harness.bridge.pause).toHaveBeenCalledWith({ root: "/repo" })
        expect(harness.toasts.at(-1)?.description).toBe("Auto ticks paused.")
    })

    it("resumes auto ticks when the resume command runs", async () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const resume = commandRegistration(harness, "resume")

        // Act
        await resume.run()

        // Assert
        expect(harness.bridge.resume).toHaveBeenCalledWith({ root: "/repo" })
        expect(harness.toasts.at(-1)?.description).toBe("Auto ticks resumed.")
    })

    it("adds a task with acceptance criteria when the add command runs", async () => {
        // Arrange
        const harness = createHarness({
            add: () => ({ result: { id: "T-0100", title: "new", status: "ready" } }),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.dialogs.prompt.mockResolvedValueOnce("New task").mockResolvedValueOnce("Done when")
        plugin.setup!(harness.setup as never)
        const add = commandRegistration(harness, "add")

        // Act
        await add.run()

        // Assert
        expect(harness.bridge.call).toHaveBeenCalledWith({
            root: "/repo",
            method: "add",
            params: { title: "New task", acceptance: "Done when", ready: true },
        })
        expect(harness.toasts.at(-1)?.description).toBe("T-0100 created.")
    })

    it("shows repository context when the context command runs", async () => {
        // Arrange
        const harness = createHarness({ context: () => ({ result: { text: "repository context" } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const context = commandRegistration(harness, "context")

        // Act
        await context.run()

        // Assert
        expect(harness.dialogs.alert).toHaveBeenCalledWith({
            title: "command.context",
            description: "repository context",
        })
    })

    it("opens the board from the session menu item", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => ({ result: { ok: true, initialized: true } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const menuItem = registration(harness, MenuItem)

        // Act
        await menuItem.run!()
        await flush()

        // Assert
        expect(harness.layout.open).toHaveBeenCalledWith("oc-fleet:board", session())
    })

    it("keeps an Inbox popup board open when its view control switches mode", async () => {
        // Arrange
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.tabList.mockReturnValue([])
        plugin.setup!(harness.setup as never)
        commandRegistration(harness, "open").run()
        await flush()
        const opened = harness.handles[0]
        const mounted = mount(() => opened.render(opened.handle))
        try {
            await flush()

            // Act
            button(mounted.container, "board.viewSide").click()
            await flush()

            // Assert
            expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens as a popup.")
            expect(harness.handles).toHaveLength(2)
        } finally {
            mounted.dispose()
        }
    })

    it("closes the popup board from its dialog close control", async () => {
        // Arrange
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo(),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.tabList.mockReturnValue([])
        plugin.setup!(harness.setup as never)
        commandRegistration(harness, "open").run()
        await flush()
        const opened = harness.handles[0]
        const mounted = mount(() => opened.render(opened.handle))
        try {
            await flush()

            // Act
            button(mounted.container, "Close").click()

            // Assert
            expect(opened.handle.close).toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("alerts when the open command runs without an active session", () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(undefined)
        plugin.setup!(harness.setup as never)
        const open = commandRegistration(harness, "open")

        // Act
        open.run()

        // Assert
        expect(harness.dialogs.alert).toHaveBeenCalledWith({ title: "title", description: "board.noSession" })
        expect(harness.dialogs.alert).toHaveBeenCalledTimes(1)
    })

    it("alerts when the view command runs without an active session", () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(undefined)
        plugin.setup!(harness.setup as never)
        const view = commandRegistration(harness, "view")

        // Act
        view.run()

        // Assert
        expect(harness.dialogs.alert).toHaveBeenCalledWith({ title: "title", description: "board.noSession" })
        expect(harness.dialogs.alert).toHaveBeenCalledTimes(1)
    })
})

// State-based render tests for the GUI board: each test mounts the board once
// with fake shell and bridge inputs and checks one region of static output.
describe("gui board rendering (state-based render tests)", () => {
    it("renders the engine loading stage while the initial ensure is pending", async () => {
        // Arrange
        const harness = createHarness({ ensure: () => new Promise(() => undefined) })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("board.loadingEngine")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the board status header summary", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_loop" }) })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const body = mounted.container.textContent ?? ""
            expect(body).toContain("1 ready · 2 doing")
            expect(body).toContain("load 2/4 (auto)")
            expect(body).toContain("needs tick: yes · alpha; beta · loop running")
        } finally {
            mounted.dispose()
        }
    })

    it("renders card owner, dependency, and review fields", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const body = mounted.container.textContent ?? ""
            expect(body).toContain("T-0001")
            expect(body).toContain("fleet-worker")
            expect(body).toContain("deps 1")
            expect(body).toContain("review 1/2")
        } finally {
            mounted.dispose()
        }
    })

    it("renders card lease, integration, and delivery stack fields", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const body = mounted.container.textContent ?? ""
            expect(body).toContain("lease expired")
            expect(body).toContain("integrated")
            expect(body).toContain("PR #42 · CI green · review approved")
            expect(body).toContain("base fleet/T-0000 · stack T-0000 #2")
        } finally {
            mounted.dispose()
        }
    })

    it("renders blocked and cancelled reasons on cards", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const body = mounted.container.textContent ?? ""
            expect(body).toContain("Blocked: waiting")
            expect(body).toContain("Cancelled: obsolete")
        } finally {
            mounted.dispose()
        }
    })

    it("renders delivery placeholders when checks and review states are missing", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("PR #7 · CI ? · review ?")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the empty lane notice", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("board.noTasks")
        } finally {
            mounted.dispose()
        }
    })
})

// Collaboration tests for the GUI board controls: each test mounts the board
// once as a rendered fixture, performs one user action through the fake shell,
// bridge, and dialog ports, and asserts the observable outcome.
describe("gui board interactions (collaboration tests)", () => {
    it("runs a tick from the board run control", async () => {
        // Arrange
        const harness = boardHarness()
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.run").click()
            await flush()

            // Assert
            expect(harness.bridge.tick).toHaveBeenCalled()
            expect(harness.toasts.at(-1)?.description).toBe("Fleet tick started.")
        } finally {
            mounted.dispose()
        }
    })

    it("pauses auto ticks from the board pause control", async () => {
        // Arrange
        let statusValue = status()
        const harness = boardHarness({ status: () => statusValue })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            statusValue = status({ paused: true })

            // Act
            button(mounted.container, "board.pause").click()
            await flush()

            // Assert
            expect(harness.bridge.pause).toHaveBeenCalledWith({ root: "/repo" })
            expect(hasButton(mounted.container, "board.resume")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("resumes auto ticks from the board resume control", async () => {
        // Arrange
        let statusValue = status({ paused: true })
        const harness = boardHarness({ status: () => statusValue })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            statusValue = status({ paused: false })

            // Act
            button(mounted.container, "board.resume").click()
            await flush()

            // Assert
            expect(harness.bridge.resume).toHaveBeenCalledWith({ root: "/repo" })
            expect(hasButton(mounted.container, "board.pause")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("adds a task from the board add control", async () => {
        // Arrange
        const harness = boardHarness()
        harness.dialogs.prompt.mockResolvedValueOnce("New task").mockResolvedValueOnce("")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.add").click()
            await flush()

            // Assert
            expect(harness.bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "add",
                params: { title: "New task", acceptance: "", ready: false },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("opens the task action picker from the Task actions control", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "Task actions").click()
            await flush()

            // Assert
            expect(harness.dialogs.select).toHaveBeenCalledWith(
                expect.objectContaining({ title: "Fleet: select task" }),
            )
        } finally {
            mounted.dispose()
        }
    })

    it("opens the fleet action picker from the Fleet actions control", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "Fleet actions").click()
            await flush()

            // Assert
            expect(harness.dialogs.select).toHaveBeenCalledWith(
                expect.objectContaining({ title: "Fleet action group" }),
            )
        } finally {
            mounted.dispose()
        }
    })

    it("filters board cards from the search control", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })
        harness.dialogs.prompt.mockResolvedValueOnce("T-0001")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.search").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Clear filter")).toBe(true)
            expect(mounted.container.textContent).not.toContain("Beta")
        } finally {
            mounted.dispose()
        }
    })

    it("clears the board filter from the Clear filter control", async () => {
        // Arrange
        const harness = boardHarness({ tasks: boardLaneTasks() })
        harness.dialogs.prompt.mockResolvedValueOnce("T-0001")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            button(mounted.container, "board.search").click()
            await flush()

            // Act
            button(mounted.container, "Clear filter").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Clear filter")).toBe(false)
            expect(mounted.container.textContent).toContain("Beta")
        } finally {
            mounted.dispose()
        }
    })

    it("opens the loop session tab from the loop control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.openLoop").click()

            // Assert
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_loop" })
        } finally {
            mounted.dispose()
        }
    })

    it("opens the coordinator session tab from the coordinator control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.openCoordinator").click()

            // Assert
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_parent" })
        } finally {
            mounted.dispose()
        }
    })

    it("refreshes the loop controls to a return-to-coordinator action", async () => {
        // Arrange
        let loopValue: LoopInfo | null = loopInfo({ session: "ses_loop", parent: "ses_parent" })
        const harness = boardHarness({ loop: () => loopValue })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            loopValue = loopInfo({ session: "ses_current", parent: "ses_parent" })

            // Act
            button(mounted.container, "board.refresh").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "board.returnCoordinator")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens the coordinator tab from the return-coordinator control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_current", parent: "ses_parent" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.returnCoordinator").click()

            // Assert
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_parent" })
        } finally {
            mounted.dispose()
        }
    })

    it("hides the loop control when a refresh returns no loop", async () => {
        // Arrange
        let loopValue: LoopInfo | null = loopInfo({ session: "ses_loop" })
        const harness = boardHarness({ loop: () => loopValue })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            loopValue = loopInfo({})

            // Act
            button(mounted.container, "board.refresh").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "board.openLoop")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })
})

describe("gui delivery stack rendering (state-based render tests)", () => {
    function mountDetail(task: TaskDetail) {
        const harness = createHarness()
        return mount(() => (
            <TaskDetailPanel
                ctx={harness.shell}
                id={task.id}
                task={task}
                loading={false}
                error={null}
                onClose={() => {}}
                onRefresh={() => {}}
                onBack={() => {}}
                canBack={false}
                trail={[]}
                onTrail={() => {}}
                childTasks={[]}
                dependencyTasks={[]}
                onActions={() => {}}
                onOpenTask={() => {}}
            />
        ))
    }

    it("renders the base branch and stack position for a stacked delivery", () => {
        const task = taskDetail({
            delivery: { base_branch: "fleet/T-0000", stack_parent_id: "T-0000", stack_order: 2 },
        })

        const mounted = mountDetail(task)

        try {
            expect(mounted.container.textContent).toContain("base fleet/T-0000 · stack T-0000 #2")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps single-root delivery rendering free of stack context", () => {
        const task = taskDetail({ delivery: { base_branch: "main", pull_request_number: 7 } })

        const mounted = mountDetail(task)

        try {
            expect(mounted.container.textContent).toContain("Delivery")
            expect(mounted.container.textContent).toContain("#7")
            expect(mounted.container.textContent).not.toContain("· stack ")
        } finally {
            mounted.dispose()
        }
    })

    it("renders placeholders when a stacked delivery is missing base and order", () => {
        const task = taskDetail({ delivery: { stack_parent_id: "T-0000" } })

        const mounted = mountDetail(task)

        try {
            expect(mounted.container.textContent).toContain("base ? · stack T-0000 #?")
        } finally {
            mounted.dispose()
        }
    })
})

describe("gui board column sorting", () => {
    const sortableTasks = [
        boardTask({ id: "T-1003", title: "Gamma", status: "ready", priority: 20, updated_at: "2026-01-01T00:00:00Z" }),
        boardTask({ id: "T-1001", title: "Alpha", status: "ready", priority: 30, updated_at: "2026-01-02T00:00:00Z" }),
        boardTask({ id: "T-1002", title: "Beta", status: "ready", priority: 10, updated_at: "2026-01-03T00:00:00Z" }),
    ]

    // Every key yields a distinct ascending order, so each column sort is proven
    // against the real board_tasks timestamps rather than the id tie-break.
    const keyedTasks = [
        boardTask({
            id: "T-2001",
            title: "Alpha",
            status: "ready",
            priority: 20,
            size: "M",
            created_at: "2026-01-04T00:00:00Z",
            updated_at: "2026-01-02T00:00:00Z",
            completed_at: "2026-01-03T00:00:00Z",
            started_at: "2026-01-01T00:00:00Z",
        }),
        boardTask({
            id: "T-2002",
            title: "Bravo",
            status: "ready",
            priority: 10,
            size: "L",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-04T00:00:00Z",
            completed_at: "2026-01-02T00:00:00Z",
            started_at: "2026-01-03T00:00:00Z",
        }),
        boardTask({
            id: "T-2003",
            title: "Charlie",
            status: "ready",
            priority: 30,
            size: "XS",
            created_at: "2026-01-03T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
            completed_at: "2026-01-04T00:00:00Z",
            started_at: "2026-01-02T00:00:00Z",
        }),
        boardTask({
            id: "T-2004",
            title: "Delta",
            status: "ready",
            priority: 40,
            size: "S",
            created_at: "2026-01-02T00:00:00Z",
            updated_at: "2026-01-03T00:00:00Z",
            completed_at: "2026-01-01T00:00:00Z",
            started_at: "2026-01-04T00:00:00Z",
        }),
    ]

    const keyOrders: Array<{ key: SortKey; expected: string[] }> = [
        { key: "priority", expected: ["T-2002", "T-2001", "T-2003", "T-2004"] },
        { key: "created", expected: ["T-2002", "T-2004", "T-2003", "T-2001"] },
        { key: "updated", expected: ["T-2003", "T-2001", "T-2004", "T-2002"] },
        { key: "completed", expected: ["T-2004", "T-2002", "T-2001", "T-2003"] },
        { key: "started", expected: ["T-2001", "T-2003", "T-2002", "T-2004"] },
        { key: "title", expected: ["T-2001", "T-2002", "T-2003", "T-2004"] },
        { key: "size", expected: ["T-2003", "T-2004", "T-2001", "T-2002"] },
    ]

    function wireBoard(tasks: BoardTask[] = sortableTasks) {
        return createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: tasks }),
            list: () => ({ result: tasks }),
            status: () => ({ result: status() }),
            loop: () => null,
        })
    }

    function sortStore(initial?: ColumnSorts) {
        let value = initial
        const set = vi.fn((next: ColumnSorts) => {
            value = next
        })
        return {
            get value() {
                return value
            },
            ready: () => true,
            set,
        }
    }

    function expectCardOrder(container: HTMLElement, ids: string[]) {
        const body = container.textContent ?? ""
        const positions = ids.map((id) => body.indexOf(id))
        expect(positions.every((position) => position >= 0)).toBe(true)
        expect([...positions].sort((left, right) => left - right)).toEqual(positions)
    }

    it("renders a sort control on every column and keeps the engine order by default", async () => {
        // Arrange
        const harness = wireBoard()

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(sortButtons(mounted.container)).toHaveLength(7)
            expectCardOrder(mounted.container, ["T-1003", "T-1001", "T-1002"])
            expect(hasButton(mounted.container, "↑")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("sorts a column by a chosen key and direction", async () => {
        // Arrange
        const harness = wireBoard()
        harness.dialogs.select.mockResolvedValueOnce("priority").mockResolvedValueOnce("asc")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            sortButtons(mounted.container)[1].click()
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1002", "T-1003", "T-1001"])
            expect(hasButton(mounted.container, "P")).toBe(true)
            expect(hasButton(mounted.container, "↑")).toBe(true)
            expect(harness.dialogs.select.mock.calls[0]?.[0]).toMatchObject({ title: "Sort ready" })
            expect(harness.dialogs.select.mock.calls[1]?.[0]).toMatchObject({ title: "Sort direction" })
        } finally {
            mounted.dispose()
        }
    })

    it("loads a persisted sort", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore({ ready: { key: "priority", direction: "asc" } })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1002", "T-1003", "T-1001"])
            expect(hasButton(mounted.container, "P")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it.each(keyOrders)("sorts the ready column by the $key key", async ({ key, expected }) => {
        // Arrange
        const harness = wireBoard(keyedTasks)
        const store = sortStore({ ready: { key, direction: "asc" } })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)

        // Assert
        try {
            await flush()
            expectCardOrder(mounted.container, expected)
        } finally {
            mounted.dispose()
        }
    })

    it("applies a persisted sort once the window store finishes loading", async () => {
        // Arrange
        const harness = wireBoard(keyedTasks)
        const [value, setValue] = createSignal<ColumnSorts | undefined>(undefined)
        const [ready, setReady] = createSignal(false)
        const store = {
            get value() {
                return value()
            },
            ready: () => ready(),
            set: vi.fn(),
        }

        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            setValue({ ready: { key: "priority", direction: "asc" } })
            setReady(true)
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-2002", "T-2001", "T-2003", "T-2004"])
        } finally {
            mounted.dispose()
        }
    })

    it("writes the chosen sort to the provided store", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore()
        harness.dialogs.select.mockResolvedValueOnce("priority").mockResolvedValueOnce("asc")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            sortButtons(mounted.container)[1].click()
            await flush()

            // Assert
            expect(store.set).toHaveBeenLastCalledWith({ ready: { key: "priority", direction: "asc" } })
        } finally {
            mounted.dispose()
        }
    })

    it("toggles a direction and persists it", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore({ ready: { key: "priority", direction: "asc" } })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            button(mounted.container, "↑").click()
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1001", "T-1003", "T-1002"])
            expect(store.set).toHaveBeenLastCalledWith({ ready: { key: "priority", direction: "desc" } })
        } finally {
            mounted.dispose()
        }
    })

    it("clears a sort back to the default order", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore({ ready: { key: "priority", direction: "asc" } })
        harness.dialogs.select.mockResolvedValueOnce("default")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            button(mounted.container, "P").click()
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1003", "T-1001", "T-1002"])
            expect(store.set).toHaveBeenLastCalledWith({})
            expect(sortButtons(mounted.container)).toHaveLength(7)
        } finally {
            mounted.dispose()
        }
    })

    it("leaves the column unsorted when the key dialog is dismissed", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore()
        harness.dialogs.select.mockResolvedValueOnce(undefined)
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            sortButtons(mounted.container)[1].click()
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1003", "T-1001", "T-1002"])
            expect(store.set).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("leaves the column unsorted when the direction dialog is dismissed", async () => {
        // Arrange
        const harness = wireBoard()
        const store = sortStore()
        harness.dialogs.select.mockResolvedValueOnce("priority").mockResolvedValueOnce(undefined)
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            sortButtons(mounted.container)[1].click()
            await flush()

            // Assert
            expectCardOrder(mounted.container, ["T-1003", "T-1001", "T-1002"])
            expect(store.set).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })
})
