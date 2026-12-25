import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { createSignal } from "solid-js"
import type { JSX } from "solid-js"
import { render } from "solid-js/web"
import { Command, Panel, TitlebarItem } from "@opencode/plugin/gui"
import plugin, { Board, type ShellContext } from "../src/gui.tsx"
import type * as GuiIpc from "../src/gui-ipc"
import type { BoardTask, GuiSession, LoopInfo, Status, TaskDetail } from "../src/gui-controller"

const ipc = vi.hoisted(() => ({ callServer: vi.fn(), clearInbox: vi.fn() }))

vi.mock("../src/gui-ipc", async (importOriginal) => {
    const actual = await importOriginal<typeof GuiIpc>()
    return { ...actual, callServer: ipc.callServer, clearInbox: ipc.clearInbox }
})

// Collaboration tests: the plugin entry point or a board component is wired to a
// narrow host context double and one command, render toggle, or card click is
// driven to assert the message sent to the host.
// State-based render microtests: a board or panel surface is mounted once with
// fixed fixture inputs and one rendered state or region is checked.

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
        log: vi.fn(async () => ({ accepted: 0 })),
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

function button(container: HTMLElement, text: string): HTMLButtonElement {
    const found = [...container.querySelectorAll("button")].find((item) => item.textContent === text)
    if (!found) throw new Error(`button not found: ${text}`)
    return found
}

describe("gui shell smoke", () => {
    beforeEach(() => {
        ipc.callServer.mockReset()
        ipc.clearInbox.mockReset()
    })

    afterEach(() => {
        vi.restoreAllMocks()
        ipc.callServer.mockReset()
        ipc.clearInbox.mockReset()
    })

    describe("command and titlebar surfaces (collaboration tests)", () => {
        it("keeps the native side panel usable for a session whose workspace has no board", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: false } }),
            })
            harness.setup.sessions.current.mockReturnValue(session())
            plugin.setup!(harness.setup as never)
            const open = commandRegistration(harness, "open")

            // Act
            open.run()
            await flush()

            // Assert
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
            harness.tabList.mockReturnValue([
                { key: "tab-other", session: { id: "ses_other", server: { id: "srv_1" } } },
            ])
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

        it("opens the board as a popup in a narrow window even with a matching shell tab", async () => {
            // Arrange: below 768px the host does not mount the side region, and
            // the board has no mobile panel view, so a shell tab alone would
            // still send the open to a hidden side panel.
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
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
            })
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
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
            })
            harness.setup.sessions.current.mockReturnValue(session())
            harness.tabList.mockReturnValue([])
            harness.view.value = { mode: "popup" }
            plugin.setup!(harness.setup as never)
            const view = commandRegistration(harness, "view")

            // Act
            view.run()
            await flush()

            // Assert
            expect(harness.layout.side.toggle).not.toHaveBeenCalled()
            expect(harness.handles).toHaveLength(1)
            expect(harness.toasts.at(-1)?.description).toBe("board.popupLayout")
        })

        it("clears a stored board tab when the board is opened in a workspace without one", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: false } }),
            })
            harness.setup.sessions.current.mockReturnValue(session())
            harness.layout.stored.mockReturnValue(["board"])
            plugin.setup!(harness.setup as never)
            const open = commandRegistration(harness, "open")

            // Act
            open.run()
            await flush()

            // Assert
            expect(harness.layout.close).toHaveBeenCalledWith("oc-fleet:board", session())
            expect(harness.layout.open).not.toHaveBeenCalled()
        })

        it("clears a stored board tab from a session whose workspace has no board", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: false } }),
            })
            const open = { id: "S-open", location: { directory: "/repo" } }
            harness.setup.sessions.list.mockReturnValue([open])
            harness.layout.stored.mockReturnValue(["board"])

            // Act
            plugin.setup!(harness.setup as never)
            await flush()

            // Assert
            expect(harness.layout.close).toHaveBeenCalledWith("oc-fleet:board", open)
        })

        it("keeps a stored board tab when the workspace has a board", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
            })
            harness.setup.sessions.list.mockReturnValue([{ id: "S-open", location: { directory: "/repo" } }])
            harness.layout.stored.mockReturnValue(["board"])

            // Act
            plugin.setup!(harness.setup as never)
            await flush()

            // Assert
            expect(harness.layout.close).not.toHaveBeenCalled()
        })

        it("does not ask for board presence when no board tab is stored", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: false } }),
            })
            harness.setup.sessions.list.mockReturnValue([
                { id: "S-unrouted" },
                { id: "S-open", location: { directory: "/repo" } },
            ])

            // Act
            plugin.setup!(harness.setup as never)
            await flush()

            // Assert
            expect(harness.bridge.call).not.toHaveBeenCalledWith(expect.objectContaining({ method: "ensure" }))
        })
    })

    describe("popup and side panel board surfaces (state-based render microtests)", () => {
        it("renders the Fleet board inside the Inbox popup", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            harness.setup.sessions.current.mockReturnValue(session())
            harness.tabList.mockReturnValue([
                { key: "tab-other", session: { id: "ses_other", server: { id: "srv_1" } } },
            ])
            plugin.setup!(harness.setup as never)
            commandRegistration(harness, "open").run()
            await flush()
            const opened = harness.handles[0]

            // Act
            const mounted = mount(() => opened.render(opened.handle))
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("Fleet board")
                expect(mounted.container.textContent).toContain("T-0001")
            } finally {
                mounted.dispose()
            }
        })

        it("shows the stamped plugin version in the Inbox popup header", async () => {
            // Arrange
            const stamped = "0.8.23+abc1234-dirty"
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({
                    result: status({ plugin_version: stamped, engine_version: "0.8.1", engine_protocol: 12 }),
                }),
                loop: () => loopInfo(),
            })
            harness.setup.sessions.current.mockReturnValue(session())
            harness.tabList.mockReturnValue([
                { key: "tab-other", session: { id: "ses_other", server: { id: "srv_1" } } },
            ])
            plugin.setup!(harness.setup as never)
            commandRegistration(harness, "open").run()
            await flush()
            const opened = harness.handles[0]

            // Act
            const mounted = mount(() => opened.render(opened.handle))
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain(`plugin ${stamped} · engine 0.8.1 · protocol 12`)
            } finally {
                mounted.dispose()
            }
        })

        it("renders the side panel board from the registered panel", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true, version: "1", protocol: 1 } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo({ session: "ses_loop", parent: "ses_parent" }),
            })
            plugin.setup!(harness.setup as never)
            const panel = registration(harness, Panel)
            const view = () => panel.render!({ session: session() })

            // Act
            const mounted = mount(view)
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("Fleet board")
                expect(mounted.container.textContent).toContain("1 ready")
                expect(mounted.container.textContent).toContain("T-0001")
            } finally {
                mounted.dispose()
            }
        })
    })

    describe("panel view toggle (collaboration tests)", () => {
        it("opens the popup board from the side panel view toggle", async () => {
            // Arrange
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

                // Act
                button(mounted.container, "board.viewPopup").click()
                await flush()

                // Assert
                expect(harness.handles).toHaveLength(1)
            } finally {
                mounted.dispose()
            }
        })
    })

    describe("board surface (state-based render microtests)", () => {
        it("renders the board for the mounted session", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask({ id: "T-0001", title: "Alpha" })] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const view = () => <Board ctx={harness.shell} session={session()} />

            // Act
            const mounted = mount(view)
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("T-0001")
            } finally {
                mounted.dispose()
            }
        })

        it("renders the missing-board notice", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: false } }),
                board_tasks: () => ({ result: [] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const view = () => <Board ctx={harness.shell} session={session()} />

            // Act
            const mounted = mount(view)
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("board.notInitialized")
                expect(mounted.container.textContent).toContain("board.notInitializedWorkspace: /repo")
                expect(mounted.container.textContent).toContain("board.notInitializedDetail")
            } finally {
                mounted.dispose()
            }
        })

        it("renders board refresh errors", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => {
                    throw new Error("board exploded")
                },
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const view = () => <Board ctx={harness.shell} session={session()} />

            // Act
            const mounted = mount(view)
            try {
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("board exploded")
            } finally {
                mounted.dispose()
            }
        })

        it("renders the loading spinner while the board is pending", async () => {
            // Arrange
            vi.useFakeTimers()
            try {
                const harness = createHarness({ ensure: () => new Promise(() => undefined) })
                const view = () => <Board ctx={harness.shell} session={session()} />

                // Act
                const mounted = mount(view)
                try {
                    await flush()

                    // Assert
                    expect(mounted.container.textContent).toContain("⠋")
                } finally {
                    mounted.dispose()
                }
            } finally {
                vi.useRealTimers()
            }
        })

        it("advances the loading spinner glyph over time", async () => {
            // Arrange
            vi.useFakeTimers()
            try {
                const harness = createHarness({ ensure: () => new Promise(() => undefined) })
                const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
                try {
                    await flush()

                    // Act
                    await vi.advanceTimersByTimeAsync(120)

                    // Assert
                    expect(mounted.container.textContent).toContain("⠙")
                } finally {
                    mounted.dispose()
                }
            } finally {
                vi.useRealTimers()
            }
        })
    })

    describe("board surface actions (collaboration tests)", () => {
        it("resets the board read models when the mounted session directory changes", async () => {
            // Arrange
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

                // Act
                setTarget(session({ directory: "/repo-2", id: "ses_other" }))
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("T-0002")
                expect(mounted.container.textContent).not.toContain("T-0001")
                expect(harness.bridge.call).toHaveBeenCalledWith({ root: "/repo-2", method: "ensure", params: {} })
            } finally {
                mounted.dispose()
            }
        })

        it("opens a read-only glossary listing terms and aliases and never calls a write method", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => ({
                    result: {
                        terms: [
                            { term: "beta", definition: "Second placeholder.", aliases: ["bb", "b2"] },
                            { term: "alpha", definition: "First placeholder.", aliases: [] },
                        ],
                    },
                }),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()

                // Act
                button(mounted.container, "board.glossary").click()
                await flush()

                // Assert
                const panel = mounted.container.querySelector<HTMLElement>("[data-glossary-panel]")!
                const text = panel.textContent ?? ""
                expect(text.indexOf("alpha")).toBeLessThan(text.indexOf("beta"))
                expect(text).toContain("Second placeholder.")
                expect(text).toContain("avoid:")
                expect(text).toContain("bb")
                expect(text).toContain("2 terms")
                const methods = harness.calls.map((call) => call.method)
                expect(methods).toContain("glossary")
                expect(methods.filter((method) => /^(term_|glossary_show)/.test(method))).toEqual([])
            } finally {
                mounted.dispose()
            }
        })

        it("shows the glossary empty state", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => ({ result: { terms: [] } }),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()

                // Act
                button(mounted.container, "board.glossary").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("No glossary terms recorded.")
            } finally {
                mounted.dispose()
            }
        })

        it("shows the glossary error state when the query fails", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => {
                    throw new Error("glossary exploded")
                },
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()

                // Act
                button(mounted.container, "board.glossary").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("Glossary unavailable: glossary exploded")
            } finally {
                mounted.dispose()
            }
        })

        it("closes the glossary panel", async () => {
            // Arrange
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => ({ result: { terms: [{ term: "alpha", definition: "First placeholder." }] } }),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                button(mounted.container, "board.glossary").click()
                await flush()

                // Act
                button(mounted.container, "Close").click()
                await flush()

                // Assert
                expect(mounted.container.querySelector("[data-glossary-panel]")).toBeNull()
            } finally {
                mounted.dispose()
            }
        })

        it("reloads the open glossary from its Refresh button", async () => {
            // Arrange
            let name = "alpha"
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => ({ result: { terms: [{ term: name, definition: "Placeholder." }] } }),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                button(mounted.container, "board.glossary").click()
                await flush()
                name = "gamma"

                // Act
                button(mounted.container, "Refresh").click()
                await flush()

                // Assert
                const text = mounted.container.querySelector("[data-glossary-panel]")!.textContent ?? ""
                expect(text).toContain("gamma")
                expect(text).not.toContain("alpha")
            } finally {
                mounted.dispose()
            }
        })

        it("refreshes an open glossary when the board refreshes", async () => {
            // Arrange
            let name = "alpha"
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => ({ result: [boardTask()] }),
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
                glossary: () => ({ result: { terms: [{ term: name, definition: "Placeholder." }] } }),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                button(mounted.container, "board.glossary").click()
                await flush()
                name = "gamma"

                // Act
                button(mounted.container, "board.refresh").click()
                await flush()

                // Assert
                expect(mounted.container.querySelector("[data-glossary-panel]")!.textContent).toContain("gamma")
            } finally {
                mounted.dispose()
            }
        })

        it("recovers from refresh errors via retry", async () => {
            // Arrange
            let failBoard = true
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => {
                    if (failBoard) throw new Error("board exploded")
                    return { result: [] }
                },
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                failBoard = false

                // Act
                button(mounted.container, "board.retry").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).not.toContain("board exploded")
                expect(mounted.container.textContent).toContain("board.noTasks")
            } finally {
                mounted.dispose()
            }
        })

        it("keeps the cards and shows a stale line when a later refresh fails", async () => {
            // Arrange
            let failBoard = false
            const harness = createHarness({
                ensure: () => ({ result: { ok: true, initialized: true } }),
                board_tasks: () => {
                    if (failBoard) throw new Error("engine busy with deliver (42s)")
                    return { result: [boardTask()] }
                },
                status: () => ({ result: status() }),
                loop: () => loopInfo(),
            })
            const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
            try {
                await flush()
                failBoard = true

                // Act
                button(mounted.container, "board.refresh").click()
                await flush()

                // Assert
                expect(mounted.container.textContent).toContain("T-0001")
                expect(mounted.container.textContent).toContain(
                    "engine busy with deliver (42s) (see plugin.engine.rpc_failed)",
                )

                // Act: the engine recovers and the user presses Retry
                failBoard = false
                button(mounted.container, "board.retry").click()
                await flush()

                // Assert: the stale line clears and the cards remain
                expect(mounted.container.querySelector('[data-testid="board-stale"]')).toBeNull()
                expect(mounted.container.textContent).toContain("T-0001")
            } finally {
                mounted.dispose()
            }
        })

        it("reports background poll failures", async () => {
            // Arrange
            vi.useFakeTimers()
            try {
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

                    // Act
                    await vi.advanceTimersByTimeAsync(3000)
                    await flush()

                    // Assert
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
            // Arrange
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

                // Act
                clickableCard(mounted.container, "Alpha").click()
                await flush()

                // Assert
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
    })
})
