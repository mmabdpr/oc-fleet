import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { createSignal } from "solid-js"
import type { JSX } from "solid-js"
import { render } from "solid-js/web"
import { Command, MenuItem, Panel, TitlebarItem } from "@opencode/plugin/gui"
import plugin, { Board, RulesPanel, TaskDetailPanel, type ShellContext } from "../src/gui.tsx"
import { FleetGui } from "../src/gui-ipc"
import type * as GuiIpc from "../src/gui-ipc"
import type { BoardTask, GuiSession, LoopInfo, ProjectRule, Status, TaskDetail } from "../src/gui-controller"
import { defaultSortState, type ColumnSort, type SortKey } from "../src/ui-model"
import { CARD_TAG_WIDTH, storedSortState, type StoredSortState } from "../src/gui-board"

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
        tick?: Handler
        t?: (key: string) => string
    } = {},
) {
    const tasks = options.tasks ?? []
    const statusValue = options.status ?? (() => status())
    const loopValue = options.loop ?? (() => loopInfo())
    return createHarness(
        {
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: tasks }),
            status: () => ({ result: statusValue() }),
            loop: () => loopValue(),
            ...(options.tick ? { tick: options.tick } : {}),
            log: () => Promise.reject(new Error("log down")),
            list: () => ({ result: tasks }),
            add: () => ({ result: { id: "T-0100", title: "new", status: "ready" } }),
        },
        options.t,
    )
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

function createHarness(handlers: Record<string, Handler> = {}, translate: (key: string) => string = (key) => key) {
    const calls: Array<{ method: string; input: Record<string, unknown> }> = []
    const logs: Array<{ root: string; records: Array<{ event: string; attrs: Record<string, unknown> }> }> = []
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
        restartLoop: vi.fn(async (input: Record<string, unknown>) => {
            calls.push({ method: "restartLoop", input })
            const handler = handlers.restartLoop
            return handler ? await handler(input) : { ok: true, action: "restarted", session: "ses_new", next_step: "" }
        }),
        log: vi.fn(async (input: Record<string, unknown>) => {
            logs.push(input as { root: string; records: Array<{ event: string; attrs: Record<string, unknown> }> })
            const handler = handlers.log
            return handler ? await handler(input) : { accepted: (input.records as unknown[])?.length ?? 0 }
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
        t: translate,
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

    return { bridge, calls, logs, toasts, tabs, dialogs, handles, layout, view, registrations, setup, shell, tabList }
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
        .map((item) => item.factory() as { id: string; run: () => unknown; title?: string })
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

const SORTABLE_COLUMNS = ["Backlog", "Ready", "In progress", "Review", "Blocked", "Done", "Cancelled"]
const translate = (key: string) => {
    const catalog = (plugin as unknown as { i18n?: { en?: Record<string, string> } }).i18n
    return catalog?.en?.[key] ?? key
}
const SORT_STATE_COLUMNS = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"]

function columnHeader(container: HTMLElement, title: string): HTMLElement {
    const label = [...container.querySelectorAll("span")].find((node) => node.textContent === title)
    const header = label?.parentElement
    if (!header) throw new Error(`column header not found: ${title}`)
    return header
}

function columnButtons(container: HTMLElement, title: string): HTMLButtonElement[] {
    return [...columnHeader(container, title).querySelectorAll("button")]
}

function columnSortButton(container: HTMLElement, title: string): HTMLButtonElement {
    const found = columnButtons(container, title).at(-1)
    if (!found) throw new Error(`sort button not found: ${title}`)
    return found
}

function columnArrowButton(container: HTMLElement, title: string): HTMLButtonElement {
    const found = columnButtons(container, title).find((item) => item.textContent === "↑" || item.textContent === "↓")
    if (!found) throw new Error(`direction arrow not found: ${title}`)
    return found
}

function columnSortLabel(container: HTMLElement, title: string): string | null {
    return columnSortButton(container, title).textContent
}

function columnDirection(container: HTMLElement, title: string): string | null {
    const found = columnButtons(container, title).find((item) => item.textContent === "↑" || item.textContent === "↓")
    return found?.textContent ?? null
}

function expectColumnOrder(container: HTMLElement, title: string, ids: string[]) {
    const column = columnHeader(container, title).parentElement
    if (!column) throw new Error(`column not found: ${title}`)
    const body = column.textContent ?? ""
    const positions = ids.map((id) => body.indexOf(id))
    expect(positions.every((position) => position >= 0)).toBe(true)
    expect([...positions].sort((left, right) => left - right)).toEqual(positions)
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
        expect(Object.keys(provided[0].value).sort()).toEqual([
            "call",
            "ensure",
            "log",
            "loop",
            "pause",
            "restartLoop",
            "resume",
            "tick",
        ])
    })

    it("translates the open-orchestrator label with orchestrator wording", () => {
        // Arrange
        const labels = plugin.i18n?.en ?? {}

        // Act
        const label = labels["board.openOrchestrator"]

        // Assert
        expect(label).toBe("Open orchestrator")
    })

    it("translates the return-orchestrator label with orchestrator wording", () => {
        // Arrange
        const labels = plugin.i18n?.en ?? {}

        // Act
        const label = labels["board.returnOrchestrator"]

        // Assert
        expect(label).toBe("Return to orchestrator")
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

    it("forwards log batches through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()
        const records = [{ event: "ui.view.open", attrs: { view: "board" } }]

        // Act
        await bridge.log({ root: "/repo", records })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "gui_log", { records })
    })

    it("forwards resume through the host IPC bridge", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.resume({ root: "/repo" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "resume", {})
    })

    it("forwards restartLoop through the host IPC bridge with the expected session", async () => {
        // Arrange
        const { host, bridge } = providedBridge()

        // Act
        await bridge.restartLoop({ root: "/repo", expectedSession: "ses_old", parent: "ses_parent" })

        // Assert
        expect(ipc.callServer).toHaveBeenLastCalledWith(host, "/repo", "restart_loop", {
            expected_session: "ses_old",
            parent: "ses_parent",
        })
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

    it("redacts the echoed session id when clearing the paused inbox fails", async () => {
        // Arrange
        const { bridge } = providedBridge()
        const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined)
        ipc.callServer.mockResolvedValueOnce({ session: "ses_broken" })
        ipc.clearInbox.mockRejectedValueOnce(new Error("unknown session: ses_broken"))

        // Act
        await bridge.pause({ root: "/repo" })

        // Assert
        const logged = String(consoleError.mock.calls[0]?.[0])
        expect(logged).toContain("cannot clear paused loop inbox: unknown session: ")
        expect(logged).not.toContain("ses_broken")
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

        it("keeps the task detail inside the side panel without opening a dialog", async () => {
            // Arrange
            const harness = detailHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} view="side" />)
            await flush()

            // Act
            clickableCard(mounted.container, "Alpha").click()
            await flush()

            // Assert
            try {
                expect(mounted.container.textContent).toContain("Acceptance criteria")
                expect(mounted.container.querySelector("[style*='position: fixed']")).toBeNull()
                expect(harness.handles).toHaveLength(0)
            } finally {
                mounted.dispose()
            }
        })

        it("shows the task detail as a modal card in the popup layout", async () => {
            // Arrange
            const harness = detailHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} view="popup" />)
            await flush()

            // Act
            clickableCard(mounted.container, "Alpha").click()
            await flush()

            // Assert
            try {
                expect(mounted.container.querySelector("[style*='position: fixed']")).not.toBeNull()
                expect(harness.handles).toHaveLength(0)
            } finally {
                mounted.dispose()
            }
        })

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

    // Test kind: collaboration test between the setup run command, the host
    // toast port, and the GUI log port when the tick bridge rejects.
    it("emits a catalog ui error when a setup action fails", async () => {
        // Arrange
        const harness = createHarness({
            tick: () => Promise.reject(new Error("tick down")),
            log: () => Promise.reject(new Error("log down")),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const run = commandRegistration(harness, "run")

        // Act
        await run.run()

        // Assert
        expect(harness.toasts.at(-1)).toMatchObject({ description: "tick down", variant: "error" })
        expect(
            harness.logs.some(
                (entry) =>
                    entry.root === "/repo" &&
                    entry.records.some(
                        (record) =>
                            record.event === "ui.error" &&
                            record.attrs.operation === "action" &&
                            record.attrs.code === "failed",
                    ),
            ),
        ).toBe(true)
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

    it("restarts the loop session when the restart command runs", async () => {
        // Arrange
        const harness = createHarness()
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const restart = commandRegistration(harness, "restart-loop")

        // Act
        await restart.run()

        // Assert
        expect(harness.bridge.restartLoop).toHaveBeenCalledWith({ root: "/repo", parent: "ses_current" })
        expect(harness.toasts.at(-1)?.description).toBe("Loop restarted. New session ses_new.")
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

    it("shows workspace context when the context command runs", async () => {
        // Arrange
        const harness = createHarness({ context: () => ({ result: { text: "workspace context" } }) })
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const context = commandRegistration(harness, "context")

        // Act
        await context.run()

        // Assert
        expect(harness.dialogs.alert).toHaveBeenCalledWith({
            title: "command.context",
            description: "workspace context",
        })
    })

    it("registers the context command with the translated workspace title", () => {
        // Arrange
        const harness = createHarness({}, translate)
        plugin.setup!(harness.setup as never)

        // Act
        const context = commandRegistration(harness, "context")

        // Assert
        expect(context.title).toBe("Fleet: Workspace context")
    })

    it("shows the translated workspace context alert", async () => {
        // Arrange
        const harness = createHarness({ context: () => ({ result: { text: "workspace context" } }) }, translate)
        harness.setup.sessions.current.mockReturnValue(session())
        plugin.setup!(harness.setup as never)
        const context = commandRegistration(harness, "context")

        // Act
        await context.run()

        // Assert
        expect(harness.dialogs.alert).toHaveBeenCalledWith({
            title: "Fleet: Workspace context",
            description: "workspace context",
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
            expect(body).toContain("1 ready · 2 in progress")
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

    it("renders card risk badges and borders with shared semantic risk tones", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", status: "ready", risk: "risky" }),
                boardTask({ id: "T-0002", status: "ready", risk: "standard" }),
                boardTask({ id: "T-0003", status: "ready", risk: "trivial" }),
                boardTask({ id: "T-0004", status: "ready", risk: "high" }),
            ],
        })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const tones: Array<[string, string]> = [
                ["risky", "var(--text-danger, #e06c75)"],
                ["standard", "var(--text-link, #4da3ff)"],
                ["trivial", "var(--text-success, #98c379)"],
                ["high", "var(--text-weak, #888)"],
            ]
            for (const [risk, color] of tones) {
                const badge = [...mounted.container.querySelectorAll<HTMLSpanElement>("span")].find(
                    (element) => element.textContent === risk,
                )
                expect(badge?.style.color).toBe(color)
                expect(badge?.parentElement?.parentElement?.style.borderLeft).toBe(`3px solid ${color}`)
            }
        } finally {
            mounted.dispose()
        }
    })

    it.each([
        ["blank", "  ", ""],
        ["zero-width", "\u200b\ufeff", "\u2060"],
        ["no-break space", "\u00a0", "\u00a0"],
    ])("renders no empty chip for a card with %s size and risk", async (_label, risk, size) => {
        // Arrange
        const harness = boardHarness({
            tasks: [boardTask({ id: "T-0001", status: "ready", risk, size })],
        })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const idChip = [...mounted.container.querySelectorAll("span")].find((el) => el.textContent === "T-0001")
            const top = idChip?.parentElement
            const chips = [...(top?.querySelectorAll("span") ?? [])].map((chip) => chip.textContent)
            expect(chips).toEqual(["T-0001", "P50"])
        } finally {
            mounted.dispose()
        }
    })

    it("renders visible size and risk text without invisible characters", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [boardTask({ id: "T-0001", status: "ready", risk: "risky\ufeff", size: "\u200bM" })],
        })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const idChip = [...mounted.container.querySelectorAll("span")].find((el) => el.textContent === "T-0001")
            const chips = [...(idChip?.parentElement?.querySelectorAll("span") ?? [])].map((chip) => chip.textContent)
            expect(chips).toEqual(["T-0001", "M", "risky", "P50"])
        } finally {
            mounted.dispose()
        }
    })

    it.each([
        ["missing", undefined],
        ["NaN", Number.NaN],
        ["infinite", Number.POSITIVE_INFINITY],
    ])("renders no priority chip for a %s priority", async (_label, priority) => {
        // Arrange
        const harness = boardHarness({
            tasks: [boardTask({ id: "T-0001", status: "ready", priority: priority as unknown as number })],
        })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const idChip = [...mounted.container.querySelectorAll("span")].find((el) => el.textContent === "T-0001")
            const chips = [...(idChip?.parentElement?.querySelectorAll("span") ?? [])].map((chip) => chip.textContent)
            expect(chips).toContain("T-0001")
            expect(chips.some((text) => text?.startsWith("P"))).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it.each([50, 0])("renders the priority chip for a finite priority of %i", async (priority) => {
        // Arrange
        const harness = boardHarness({
            tasks: [boardTask({ id: "T-0001", status: "ready", priority })],
        })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            const idChip = [...mounted.container.querySelectorAll("span")].find((el) => el.textContent === "T-0001")
            const chips = [...(idChip?.parentElement?.querySelectorAll("span") ?? [])].map((chip) => chip.textContent)
            expect(chips).toContain(`P${priority}`)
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

    it("renders the waiting-for-quota marker on a waiting card", async () => {
        // Arrange
        const waiting = boardTask({
            id: "T-0009",
            status: "review",
            title: "Waiting card",
            quota_wait: { role: "reviewer", stage: "review", since: "2026-01-02T00:00:00Z", reason: "exhausted" },
        })
        const harness = boardHarness({ tasks: [waiting] })

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(mounted.container.textContent ?? "").toContain("waiting for quota")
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

    it("restarts the loop session from the board restart control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_old" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.restartLoop").click()
            await flush()

            // Assert
            expect(harness.bridge.restartLoop).toHaveBeenCalledWith({
                root: "/repo",
                expectedSession: "ses_old",
                parent: "ses_current",
            })
        } finally {
            mounted.dispose()
        }
    })

    for (const view of ["side", "popup"] as const) {
        it(`renders the restart loop control in the ${view} layout`, async () => {
            // Arrange
            const harness = boardHarness()
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} view={view} />)
            try {
                await flush()

                // Act
                const present = hasButton(mounted.container, "board.restartLoop")

                // Assert
                expect(present).toBe(true)
            } finally {
                mounted.dispose()
            }
        })
    }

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

    it("shows tag chips and a +N overflow on cards and nothing for untagged cards", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({
                    id: "T-0001",
                    title: "Alpha",
                    tags: ["alpha", "beta", "gamma", "delta", "epsilon", "zeta"],
                }),
                boardTask({ id: "T-0002", title: "Beta" }),
            ],
        })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            // Act
            await flush()

            // Assert
            const chips = [...mounted.container.querySelectorAll('[data-testid="card-tags"]')]
            expect(chips).toHaveLength(1)
            expect(chips[0].textContent).toMatch(/^#alpha .* \+\d+$/)
        } finally {
            mounted.dispose()
        }
    })

    it("filters every column by the board-wide tag control without a server call", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta", status: "doing" }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("#GUI")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            const calls = harness.bridge.call.mock.calls.length

            // Act
            button(mounted.container, "Tags").click()
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).not.toContain("Beta")
            expect(hasButton(mounted.container, "Tags: #gui")).toBe(true)
            expect(harness.bridge.call.mock.calls.length).toBe(calls)
        } finally {
            mounted.dispose()
        }
    })

    it("filters only one column by its tag control and keeps other columns", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta" }),
                boardTask({ id: "T-0003", title: "Gamma", status: "doing" }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("gui")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            columnButtons(mounted.container, "Ready")[0].click()
            await flush()

            // Assert
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).not.toContain("Beta")
            expect(mounted.container.textContent).toContain("Gamma")
            expect(columnButtons(mounted.container, "Ready")[0].textContent).toBe("#1")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the tag filter when the board search text changes", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta" }),
                boardTask({ id: "T-0003", title: "Toml", tags: ["gui"] }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("gui").mockResolvedValueOnce("a")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            button(mounted.container, "Tags").click()
            await flush()

            // Act
            button(mounted.container, "board.search").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Tags: #gui")).toBe(true)
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).not.toContain("Beta")
            expect(mounted.container.textContent).not.toContain("Toml")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the tag filter when a column sort changes", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta" }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("gui")
        harness.dialogs.select.mockResolvedValueOnce("priority")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            button(mounted.container, "Tags").click()
            await flush()

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Tags: #gui")).toBe(true)
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).not.toContain("Beta")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps the tag filter when a sync refresh reloads the tasks", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta" }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("gui")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            button(mounted.container, "Tags").click()
            await flush()

            // Act
            button(mounted.container, "board.refresh").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Tags: #gui")).toBe(true)
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).not.toContain("Beta")
        } finally {
            mounted.dispose()
        }
    })

    it("isolates a column tag filter from the other columns", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [
                boardTask({ id: "T-0001", title: "Alpha", tags: ["gui"] }),
                boardTask({ id: "T-0002", title: "Beta" }),
                boardTask({ id: "T-0003", title: "Gamma", status: "doing" }),
                boardTask({ id: "T-0004", title: "Delta", status: "doing", tags: ["gui"] }),
            ],
        })
        harness.dialogs.prompt.mockResolvedValueOnce("gui").mockResolvedValueOnce("gui")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            columnButtons(mounted.container, "Ready")[0].click()
            await flush()

            // Act
            columnButtons(mounted.container, "In progress")[0].click()
            await flush()

            // Assert
            expect(columnButtons(mounted.container, "Ready")[0].textContent).toBe("#1")
            expect(columnButtons(mounted.container, "In progress")[0].textContent).toBe("#1")
            expect(mounted.container.textContent).not.toContain("Beta")
            expect(mounted.container.textContent).not.toContain("Gamma")
            expect(mounted.container.textContent).toContain("Alpha")
            expect(mounted.container.textContent).toContain("Delta")
        } finally {
            mounted.dispose()
        }
    })

    it("renders card tags on a single clipped line so narrow columns do not grow taller", async () => {
        // Arrange
        const harness = boardHarness({
            tasks: [boardTask({ id: "T-0001", title: "Alpha", tags: ["alpha", "beta", "gamma", "delta", "epsilon"] })],
        })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            // Act
            await flush()

            // Assert
            const chip = mounted.container.querySelector('[data-testid="card-tags"]') as HTMLElement
            expect(chip.style.whiteSpace).toBe("nowrap")
            expect(chip.style.overflow).toBe("hidden")
            expect(chip.style.textOverflow).toBe("ellipsis")
            expect((chip.textContent ?? "").length).toBeLessThanOrEqual(CARD_TAG_WIDTH)
        } finally {
            mounted.dispose()
        }
    })

    it("leaves the tag filter unchanged when the tag prompt is dismissed", async () => {
        // Arrange
        const harness = boardHarness({ tasks: [boardTask({ id: "T-0001", title: "Alpha" })] })
        harness.dialogs.prompt.mockResolvedValueOnce(undefined)
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "Tags").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Tags")).toBe(true)
            expect(mounted.container.textContent).toContain("Alpha")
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

    it("opens the orchestrator session tab from the orchestrator control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.openOrchestrator").click()

            // Assert
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_parent" })
        } finally {
            mounted.dispose()
        }
    })

    it("renders the translated open orchestrator action", async () => {
        // Arrange
        const harness = boardHarness({
            loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }),
            t: translate,
        })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            // Act
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Open orchestrator")).toBe(true)
            expect(hasButton(mounted.container, "Open coordinator")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("renders the translated return to orchestrator action", async () => {
        // Arrange
        const harness = boardHarness({
            loop: () => loopInfo({ session: "ses_current", parent: "ses_parent" }),
            t: translate,
        })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            // Act
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Return to orchestrator")).toBe(true)
            expect(hasButton(mounted.container, "Return to coordinator")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("refreshes the loop controls to a return-to-orchestrator action", async () => {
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
            expect(hasButton(mounted.container, "board.returnOrchestrator")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("opens the orchestrator tab from the return-orchestrator control", async () => {
        // Arrange
        const harness = boardHarness({ loop: () => loopInfo({ session: "ses_current", parent: "ses_parent" }) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            button(mounted.container, "board.returnOrchestrator").click()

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

describe("gui board column sorting (collaboration and state-based render tests)", () => {
    const sortableTasks = [
        boardTask({ id: "T-1003", title: "Gamma", status: "ready", priority: 20, updated_at: "2026-01-01T00:00:00Z" }),
        boardTask({ id: "T-1001", title: "Alpha", status: "ready", priority: 30, updated_at: "2026-01-02T00:00:00Z" }),
        boardTask({ id: "T-1002", title: "Beta", status: "ready", priority: 10, updated_at: "2026-01-03T00:00:00Z" }),
    ]

    const multiColumnTasks = [
        boardTask({ id: "T-3101", status: "backlog", priority: 20, updated_at: "2026-01-01T00:00:00Z" }),
        boardTask({ id: "T-3102", status: "backlog", priority: 10, updated_at: "2026-01-03T00:00:00Z" }),
        boardTask({ id: "T-3103", status: "backlog", priority: 30, updated_at: "2026-01-02T00:00:00Z" }),
        boardTask({ id: "T-3001", status: "ready", priority: 20, updated_at: "2026-01-01T00:00:00Z" }),
        boardTask({ id: "T-3002", status: "ready", priority: 10, updated_at: "2026-01-03T00:00:00Z" }),
        boardTask({ id: "T-3003", status: "ready", priority: 30, updated_at: "2026-01-02T00:00:00Z" }),
    ]

    const completedTasks = [
        boardTask({ id: "T-4001", status: "done", completed_at: "2026-01-01T00:00:00Z" }),
        boardTask({ id: "T-4002", status: "done", completed_at: "2026-01-03T00:00:00Z" }),
        boardTask({ id: "T-4003", status: "done", completed_at: "2026-01-02T00:00:00Z" }),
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

    function sortStore(initial?: StoredSortState) {
        let value = initial
        const set = vi.fn((next: StoredSortState) => {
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

    function columnsWith(sort: ColumnSort): Record<string, ColumnSort> {
        return Object.fromEntries(SORT_STATE_COLUMNS.map((column) => [column, { ...sort }]))
    }

    function persistedSort(overrides: Partial<StoredSortState> = {}): StoredSortState {
        return { ...storedSortState(defaultSortState()), ...overrides }
    }

    function persistedReadySort(key: SortKey): StoredSortState {
        const sort: ColumnSort = { key, direction: "asc" }
        return persistedSort({
            sync: false,
            active: sort,
            columns: { ...columnsWith({ key: "updated", direction: "desc" }), ready: sort },
        })
    }

    function expectCardOrder(container: HTMLElement, ids: string[]) {
        const body = container.textContent ?? ""
        const positions = ids.map((id) => body.indexOf(id))
        expect(positions.every((position) => position >= 0)).toBe(true)
        expect([...positions].sort((left, right) => left - right)).toEqual(positions)
    }

    it("applies the latest-change-first default sort with compact controls on load", async () => {
        // Arrange
        const harness = wireBoard(sortableTasks)

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Assert
            expect(SORTABLE_COLUMNS.map((title) => columnSortLabel(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("Last changed"),
            )
            expect(SORTABLE_COLUMNS.map((title) => columnDirection(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("↓"),
            )
            expect(hasButton(mounted.container, "Sort")).toBe(false)
            expect(hasButton(mounted.container, "Link sorts: on")).toBe(true)
            expectCardOrder(mounted.container, ["T-1002", "T-1001", "T-1003"])
            expect(harness.dialogs.select).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("opens one column-filtered dialog and syncs every column with the key default direction", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        harness.dialogs.select.mockResolvedValueOnce("priority")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            const callsBefore = harness.calls.length

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expect(harness.calls).toHaveLength(callsBefore)
            expect(harness.dialogs.select).toHaveBeenCalledTimes(1)
            const call = harness.dialogs.select.mock.calls[0]?.[0]
            expect(call).toMatchObject({ title: "Sort Ready", current: "updated" })
            expect((call?.options as unknown as Array<{ value: string }>).map((option) => option.value)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "title",
                "size",
            ])
            expect(SORTABLE_COLUMNS.map((title) => columnSortLabel(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("Priority"),
            )
            expect(SORTABLE_COLUMNS.map((title) => columnDirection(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("↓"),
            )
            expectColumnOrder(mounted.container, "Ready", ["T-3003", "T-3001", "T-3002"])
            expectColumnOrder(mounted.container, "Backlog", ["T-3103", "T-3101", "T-3102"])
        } finally {
            mounted.dispose()
        }
    })

    it("offers backlog only applicable sort choices and keeps state when dismissed", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore()
        harness.dialogs.select.mockResolvedValueOnce(undefined)
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Backlog").click()
            await flush()

            // Assert
            expect(harness.dialogs.select).toHaveBeenCalledTimes(1)
            const call = harness.dialogs.select.mock.calls[0]?.[0]
            expect(call).toMatchObject({ title: "Sort Backlog", current: "updated" })
            expect((call?.options as unknown as Array<{ value: string }>).map((option) => option.value)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "title",
                "size",
            ])
            expectColumnOrder(mounted.container, "Backlog", ["T-3102", "T-3103", "T-3101"])
            expect(store.set).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("offers completed time for done and applies its descending default direction", async () => {
        // Arrange
        const harness = wireBoard(completedTasks)
        harness.dialogs.select.mockResolvedValueOnce("completed")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Done").click()
            await flush()

            // Assert
            const call = harness.dialogs.select.mock.calls[0]?.[0]
            expect((call?.options as unknown as Array<{ value: string }>).map((option) => option.value)).toEqual([
                "default",
                "priority",
                "created",
                "updated",
                "completed",
                "started",
                "title",
                "size",
            ])
            expect(columnSortLabel(mounted.container, "Done")).toBe("Completed")
            expect(columnDirection(mounted.container, "Done")).toBe("↓")
            expectColumnOrder(mounted.container, "Done", ["T-4002", "T-4003", "T-4001"])
        } finally {
            mounted.dispose()
        }
    })

    it("writes the chosen sort state to the provided store", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore()
        harness.dialogs.select.mockResolvedValueOnce("priority")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expect(store.set).toHaveBeenLastCalledWith({
                sync: true,
                active: { key: "priority", direction: "desc" },
                columns: columnsWith({ key: "priority", direction: "desc" }),
            })
        } finally {
            mounted.dispose()
        }
    })

    it("loads a persisted sort state", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(
            persistedSort({
                sync: false,
                active: { key: "priority", direction: "asc" },
                columns: {
                    ...columnsWith({ key: "updated", direction: "desc" }),
                    ready: { key: "priority", direction: "asc" },
                },
            }),
        )

        // Act
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Assert
            expectColumnOrder(mounted.container, "Ready", ["T-3002", "T-3001", "T-3003"])
            expectColumnOrder(mounted.container, "Backlog", ["T-3102", "T-3103", "T-3101"])
            expect(columnSortLabel(mounted.container, "Ready")).toBe("Priority")
            expect(columnDirection(mounted.container, "Ready")).toBe("↑")
            expect(hasButton(mounted.container, "Link sorts: off")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it.each(keyOrders)("sorts the ready column by the $key key", async ({ key, expected }) => {
        // Arrange
        const harness = wireBoard(keyedTasks)
        const store = sortStore(persistedReadySort(key))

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

    it("applies a persisted sort state once the window store finishes loading", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const [loaded, setLoaded] = createSignal<{ value?: StoredSortState; ready: boolean }>({ ready: false })
        const store = {
            get value() {
                return loaded().value
            },
            ready: () => loaded().ready,
            set: vi.fn(),
        }
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            setLoaded({
                ready: true,
                value: persistedSort({
                    sync: false,
                    active: { key: "priority", direction: "asc" },
                    columns: {
                        ...columnsWith({ key: "updated", direction: "desc" }),
                        ready: { key: "priority", direction: "asc" },
                    },
                }),
            })
            await flush()

            // Assert
            expectColumnOrder(mounted.container, "Ready", ["T-3002", "T-3001", "T-3003"])
        } finally {
            mounted.dispose()
        }
    })

    it("flips every column direction with the arrow while synced and persists it", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(persistedSort())
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnArrowButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expect(SORTABLE_COLUMNS.map((title) => columnDirection(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("↑"),
            )
            expectColumnOrder(mounted.container, "Ready", ["T-3001", "T-3003", "T-3002"])
            expectColumnOrder(mounted.container, "Backlog", ["T-3101", "T-3103", "T-3102"])
            expect(store.set).toHaveBeenLastCalledWith({
                sync: true,
                active: { key: "updated", direction: "asc" },
                columns: columnsWith({ key: "updated", direction: "asc" }),
            })
        } finally {
            mounted.dispose()
        }
    })

    it("turns sort sync off with the compact sync toggle", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore()
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            button(mounted.container, "Link sorts: on").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Link sorts: off")).toBe(true)
            expectColumnOrder(mounted.container, "Ready", ["T-3002", "T-3003", "T-3001"])
            expect(store.set).toHaveBeenLastCalledWith({
                sync: false,
                active: { key: "updated", direction: "desc" },
                columns: columnsWith({ key: "updated", direction: "desc" }),
            })
        } finally {
            mounted.dispose()
        }
    })

    it("preserves independent per-column sorts when sync is off", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(
            persistedSort({ sync: false, columns: columnsWith({ key: "updated", direction: "desc" }) }),
        )
        harness.dialogs.select.mockResolvedValueOnce("priority")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expectColumnOrder(mounted.container, "Ready", ["T-3003", "T-3001", "T-3002"])
            expectColumnOrder(mounted.container, "Backlog", ["T-3102", "T-3103", "T-3101"])
            expect(store.set).toHaveBeenLastCalledWith({
                sync: false,
                active: { key: "priority", direction: "desc" },
                columns: {
                    ...columnsWith({ key: "updated", direction: "desc" }),
                    ready: { key: "priority", direction: "desc" },
                },
            })
        } finally {
            mounted.dispose()
        }
    })

    it("re-enables sync and applies the active sort to every column", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(
            persistedSort({
                sync: false,
                active: { key: "priority", direction: "asc" },
                columns: {
                    ...columnsWith({ key: "updated", direction: "desc" }),
                    ready: { key: "priority", direction: "asc" },
                },
            }),
        )
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            button(mounted.container, "Link sorts: off").click()
            await flush()

            // Assert
            expect(hasButton(mounted.container, "Link sorts: on")).toBe(true)
            expectColumnOrder(mounted.container, "Backlog", ["T-3102", "T-3101", "T-3103"])
            expectColumnOrder(mounted.container, "Ready", ["T-3002", "T-3001", "T-3003"])
            expect(store.set).toHaveBeenLastCalledWith({
                sync: true,
                active: { key: "priority", direction: "asc" },
                columns: columnsWith({ key: "priority", direction: "asc" }),
            })
        } finally {
            mounted.dispose()
        }
    })

    it("opens the sort dialog from the unsorted engine-order state", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(persistedSort({ active: undefined, columns: {} }))
        harness.dialogs.select.mockResolvedValueOnce("priority")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expect(harness.dialogs.select.mock.calls[0]?.[0]).toMatchObject({
                title: "Sort Ready",
                current: "default",
            })
            expectColumnOrder(mounted.container, "Ready", ["T-3003", "T-3001", "T-3002"])
            expectColumnOrder(mounted.container, "Backlog", ["T-3103", "T-3101", "T-3102"])
            expect(columnSortLabel(mounted.container, "Ready")).toBe("Priority")
            expect(columnDirection(mounted.container, "Ready")).toBe("↓")
        } finally {
            mounted.dispose()
        }
    })

    it("clears every column back to engine order with the default choice", async () => {
        // Arrange
        const harness = wireBoard(multiColumnTasks)
        const store = sortStore(
            persistedSort({
                active: { key: "priority", direction: "asc" },
                columns: columnsWith({ key: "priority", direction: "asc" }),
            }),
        )
        harness.dialogs.select.mockResolvedValueOnce("default")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} sortStore={store} />)
        try {
            await flush()

            // Act
            columnSortButton(mounted.container, "Ready").click()
            await flush()

            // Assert
            expectColumnOrder(mounted.container, "Ready", ["T-3001", "T-3002", "T-3003"])
            expect(SORTABLE_COLUMNS.map((title) => columnSortLabel(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill("Sort"),
            )
            expect(SORTABLE_COLUMNS.map((title) => columnDirection(mounted.container, title))).toEqual(
                Array(SORTABLE_COLUMNS.length).fill(null),
            )
            expect(store.set).toHaveBeenLastCalledWith({ sync: true, active: undefined, columns: {} })
        } finally {
            mounted.dispose()
        }
    })
})

// Collaboration tests for GUI logging producers: the board talks to the host
// logging port, never the legacy call("log") command, and log failures are swallowed.
describe("gui logging producers (collaboration tests)", () => {
    it("emits catalog ui view and refresh records when the board mounts", async () => {
        // Arrange
        const harness = boardHarness()
        let mounted: ReturnType<typeof mount> | undefined
        try {
            // Act
            mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            await flush()

            // Assert
            expect(
                harness.logs.some(
                    (entry) =>
                        entry.root === "/repo" &&
                        entry.records.some(
                            (record) => record.event === "ui.view.open" && record.attrs.view === "board",
                        ),
                ),
            ).toBe(true)
            expect(
                harness.logs.some((entry) =>
                    entry.records.some(
                        (record) => record.event === "ui.action.invoke" && record.attrs.action === "refresh",
                    ),
                ),
            ).toBe(true)
            expect(harness.calls.some((entry) => entry.method === "log")).toBe(false)
        } finally {
            mounted?.dispose()
        }
    })

    it("emits a catalog ui action record when board.run is clicked", async () => {
        // Arrange
        const harness = boardHarness()
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            harness.logs.length = 0

            // Act
            button(mounted.container, "board.run").click()
            await flush()

            // Assert
            expect(
                harness.logs.some((entry) =>
                    entry.records.some(
                        (record) => record.event === "ui.action.invoke" && record.attrs.action === "run",
                    ),
                ),
            ).toBe(true)
            expect(harness.calls.some((entry) => entry.method === "log")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("swallows a rejected log write while board controls keep working", async () => {
        // Arrange
        const harness = boardHarness()
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            harness.logs.length = 0

            // Act
            button(mounted.container, "board.run").click()
            await flush()

            // Assert
            expect(harness.bridge.log).toHaveBeenCalled()
            expect(harness.calls.some((entry) => entry.method === "tick")).toBe(true)
            expect(
                harness.logs.some((entry) =>
                    entry.records.some(
                        (record) => record.event === "ui.action.invoke" && record.attrs.action === "run",
                    ),
                ),
            ).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    // Test kind: collaboration test between the Board run action, the host
    // toast port, and the GUI log port when the tick bridge rejects.
    it("emits a catalog ui error when a Board action fails", async () => {
        // Arrange
        const harness = boardHarness({ tick: () => Promise.reject(new Error("tick down")) })
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()
            harness.logs.length = 0

            // Act
            button(mounted.container, "board.run").click()
            await flush()

            // Assert
            expect(harness.toasts.at(-1)).toMatchObject({ description: "tick down", variant: "error" })
            expect(
                harness.logs.some(
                    (entry) =>
                        entry.root === "/repo" &&
                        entry.records.some(
                            (record) =>
                                record.event === "ui.error" &&
                                record.attrs.operation === "action" &&
                                record.attrs.code === "failed",
                        ),
                ),
            ).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("emits a catalog ui error when a refresh fails", async () => {
        // Arrange
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => Promise.reject(new Error("board down")),
            status: () => Promise.reject(new Error("status down")),
            loop: () => null,
        })
        let mounted: ReturnType<typeof mount> | undefined
        try {
            // Act
            mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            await flush()

            // Assert
            expect(
                harness.logs.some((entry) =>
                    entry.records.some(
                        (record) =>
                            record.event === "ui.error" &&
                            record.attrs.operation === "refresh" &&
                            record.attrs.code === "failed",
                    ),
                ),
            ).toBe(true)
        } finally {
            mounted?.dispose()
        }
    })
})

describe("gui board layout chain (state-based render tests)", () => {
    function layout(container: HTMLElement) {
        const root = container.firstElementChild as HTMLElement
        const columns = [...root.children].find(
            (item) => (item as HTMLElement).style.overflowX === "auto",
        ) as HTMLElement
        const column = columns.firstElementChild as HTMLElement
        const cards = column.children[1] as HTMLElement
        return { root, columns, column, cards }
    }

    it("bounds the root and lets each column scroll its own cards", async () => {
        // Arrange
        const harness = boardHarness()
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            await flush()

            // Act
            const { root, columns, column, cards } = layout(mounted.container)

            // Assert
            expect({
                rootHeight: root.style.height,
                rootMax: root.style.maxHeight,
                rootOverflow: root.style.overflow,
                columnsOverflowY: columns.style.overflowY,
                columnsOverflowX: columns.style.overflowX,
                columnsMin: columns.style.minHeight,
                columnMax: column.style.maxHeight,
                columnMin: column.style.minHeight,
                cardsOverflowY: cards.style.overflowY,
                cardsMin: cards.style.minHeight,
                rootMin: root.style.minHeight,
            }).toEqual({
                rootHeight: "100%",
                rootMax: "100vh",
                rootOverflow: "hidden",
                columnsOverflowY: "hidden",
                columnsOverflowX: "auto",
                columnsMin: "0px",
                columnMax: "100%",
                columnMin: "0px",
                cardsOverflowY: "auto",
                cardsMin: "0px",
                rootMin: "0px",
            })
        } finally {
            mounted.dispose()
        }
    })
})
