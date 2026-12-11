import { describe, expect, it, vi } from "vitest"
import type { JSX } from "solid-js"
import { render } from "solid-js/web"
import { Command, MenuItem, Panel, TitlebarItem } from "@opencode/plugin/gui"
import plugin, { Board, type ShellContext } from "../src/gui.tsx"
import type { BoardTask, GuiSession, LoopInfo, Status } from "../src/gui-controller"

// Collaboration tests: the JSX shell receives a narrow host context double. The
// double renders real DOM nodes for the host's Button/Dialog primitives, so the
// tests drive the same handlers a desktop user drives.

function FakeButton(props: Parameters<ShellContext["ui"]["Button"]>[0]) {
    return (
        <button
            type="button"
            disabled={props.disabled}
            data-variant={props.variant ?? "neutral"}
            onClick={(event: MouseEvent) => props.onClick?.(event)}
        >
            {props.children}
        </button>
    )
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

function deferred<T = unknown>() {
    let resolve!: (value: T) => void
    let reject!: (reason: unknown) => void
    const promise = new Promise<T>((res, rej) => {
        resolve = res
        reject = rej
    })
    return { promise, resolve, reject }
}

async function flush(rounds = 12) {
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
        updated_at: "2026-01-02T00:00:00Z",
        ...overrides,
    }
}

function loopInfo(overrides: Partial<LoopInfo> = {}): LoopInfo {
    return { paused: false, running: true, ticks: 3, ...overrides }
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
    const dialogs = {
        alert: vi.fn(async (_options: unknown) => undefined),
        prompt: vi.fn(async (_options: unknown): Promise<string | undefined> => undefined),
        select: vi.fn<ShellContext["dialogs"]["select"]>(async () => undefined),
        confirm: vi.fn<ShellContext["dialogs"]["confirm"]>(async () => false),
    }
    const handles: Array<{ render: (dialog: DialogHandle) => JSX.Element; handle: DialogHandle }> = []
    const layout = {
        close: vi.fn(),
        open: vi.fn(),
        side: { opened: vi.fn(() => false), toggle: vi.fn() },
    }
    const view: { value: { mode: "side" | "popup" } | undefined } = { value: undefined }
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
        sessions: { current: vi.fn(() => undefined as GuiSession | undefined) },
        storage: {
            store: () => ({
                get value() {
                    return view.value
                },
                update: (update: (draft: { mode: "side" | "popup" }) => void) => {
                    const draft = { ...(view.value ?? { mode: "side" as const }) }
                    update(draft)
                    view.value = draft
                },
            }),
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

    return { bridge, calls, toasts, tabs, dialogs, handles, layout, view, registrations, setup, shell }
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

describe("gui shell", () => {
    it("registers the panel, commands, menu item, and titlebar item", () => {
        const harness = createHarness()
        plugin.setup!(harness.setup as never)

        const panel = registration(harness, Panel)
        expect(panel.list?.({ open: [] })).toEqual([])
        expect(panel.list?.({ open: ["board"] })).toEqual([{ id: "board", title: "panel.title", closable: "hover" }])
        expect(registration(harness, Command).title).toBe("command.open")
        expect(registration(harness, MenuItem).title).toBe("panel.title")
        expect(registration(harness, TitlebarItem).title).toBe("command.open")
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
        } finally {
            mounted.dispose()
        }
    })

    it("runs every setup action and renders the popup board", async () => {
        const harness = createHarness({
            ensure: () => ({ result: { ok: true, initialized: true } }),
            board_tasks: () => ({ result: [boardTask()] }),
            status: () => ({ result: status() }),
            loop: () => loopInfo({ session: "ses_loop" }),
            context: () => ({ result: { text: "repository context" } }),
            add: () => ({ result: { id: "T-0100", title: "new", status: "ready" } }),
        })
        harness.setup.sessions.current.mockReturnValue(session())
        harness.dialogs.prompt.mockResolvedValueOnce("New task").mockResolvedValueOnce("Done when")
        harness.layout.side.opened.mockReturnValueOnce(false).mockReturnValue(true)
        plugin.setup!(harness.setup as never)

        const commands = harness.registrations
            .filter((item) => item.token === Command)
            .map((item) => item.factory() as { id: string; run: () => unknown })
        const command = (id: string) => commands.find((item) => item.id === id)!

        command("open").run()
        expect(harness.layout.side.toggle).toHaveBeenCalledTimes(1)
        expect(harness.layout.open).toHaveBeenCalledWith("oc-fleet:board", session())

        command("view").run()
        expect(harness.handles).toHaveLength(1)
        expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens as a popup.")
        command("view").run()
        expect(harness.layout.side.toggle).toHaveBeenCalledTimes(1)
        expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens in the side panel.")

        await command("run").run()
        expect(harness.bridge.tick).toHaveBeenCalledWith({ root: "/repo", force: true, parent: "ses_current" })
        await command("loop").run()
        expect(harness.tabs).toEqual([{ server: "srv_1", id: "ses_loop" }])
        await command("pause").run()
        await command("resume").run()
        await command("add").run()
        expect(harness.bridge.call).toHaveBeenCalledWith({
            root: "/repo",
            method: "add",
            params: { title: "New task", acceptance: "Done when", ready: true },
        })
        await command("context").run()
        expect(harness.dialogs.alert).toHaveBeenCalledWith({
            title: "command.context",
            description: "repository context",
        })

        await registration(harness, MenuItem).run!()
        await registration(harness, TitlebarItem).run!()

        const opened = harness.handles[0]
        const mounted = mount(() => opened.render(opened.handle))
        try {
            await flush()
            expect(mounted.container.textContent).toContain("Fleet board")
            button(mounted.container, "board.viewSide").click()
            expect(harness.toasts.at(-1)?.description).toBe("Fleet board opens as a popup.")
            button(mounted.container, "Close").click()
            expect(opened.handle.close).toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }

        harness.setup.sessions.current.mockReturnValue(undefined)
        command("open").run()
        command("view").run()
        expect(harness.dialogs.alert).toHaveBeenCalledWith({ title: "title", description: "board.noSession" })
        expect(harness.dialogs.alert).toHaveBeenCalledTimes(3)
    })

    it("renders every board lane, card field, and header control", async () => {
        const tasks = [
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
        let statusValue = status()
        let loopValue: LoopInfo | null = loopInfo({ session: "ses_loop", parent: "ses_parent" })
        const ensure = deferred<unknown>()
        const harness = createHarness({
            ensure: () => ensure.promise,
            board_tasks: () => ({ result: tasks }),
            status: () => ({ result: statusValue }),
            loop: () => loopValue,
            log: () => Promise.reject(new Error("log down")),
            list: () => ({ result: tasks }),
            add: () => ({ result: { id: "T-0100", title: "new", status: "ready" } }),
        })
        harness.dialogs.prompt.mockResolvedValueOnce("New task").mockResolvedValueOnce("")
        const mounted = mount(() => <Board ctx={harness.shell} session={session()} />)
        try {
            expect(mounted.container.textContent).toContain("board.loadingEngine")
            ensure.resolve({ result: { ok: true, initialized: true } })
            await flush()

            expect(mounted.container.textContent).toContain("1 ready · 2 doing")
            expect(mounted.container.textContent).toContain("load 2/4 (auto)")
            expect(mounted.container.textContent).toContain("needs tick: yes · alpha; beta · loop running")
            expect(mounted.container.textContent).toContain("T-0001")
            expect(mounted.container.textContent).toContain("fleet-worker")
            expect(mounted.container.textContent).toContain("deps 1")
            expect(mounted.container.textContent).toContain("review 1/2")
            expect(mounted.container.textContent).toContain("lease expired")
            expect(mounted.container.textContent).toContain("integrated")
            expect(mounted.container.textContent).toContain("PR #42 · CI green · review approved")
            expect(mounted.container.textContent).toContain("Blocked: waiting")
            expect(mounted.container.textContent).toContain("Cancelled: obsolete")
            expect(mounted.container.textContent).toContain("PR #7 · CI ? · review ?")
            expect(mounted.container.textContent).toContain("board.noTasks")

            button(mounted.container, "board.run").click()
            await flush()
            expect(harness.bridge.tick).toHaveBeenCalled()
            expect(harness.toasts.at(-1)?.description).toBe("Fleet tick started.")

            statusValue = status({ paused: true })
            button(mounted.container, "board.pause").click()
            await flush()
            expect(harness.bridge.pause).toHaveBeenCalledWith({ root: "/repo" })
            expect(hasButton(mounted.container, "board.resume")).toBe(true)

            statusValue = status({ paused: false })
            button(mounted.container, "board.resume").click()
            await flush()
            expect(harness.bridge.resume).toHaveBeenCalledWith({ root: "/repo" })
            expect(hasButton(mounted.container, "board.pause")).toBe(true)

            button(mounted.container, "board.add").click()
            await flush()
            expect(harness.bridge.call).toHaveBeenCalledWith({
                root: "/repo",
                method: "add",
                params: { title: "New task", acceptance: "", ready: false },
            })

            button(mounted.container, "Task actions").click()
            await flush()
            expect(harness.dialogs.select).toHaveBeenCalled()
            button(mounted.container, "Fleet actions").click()
            await flush()

            harness.dialogs.prompt.mockResolvedValueOnce("T-0001")
            button(mounted.container, "board.search").click()
            await flush()
            expect(hasButton(mounted.container, "Clear filter")).toBe(true)
            expect(mounted.container.textContent).not.toContain("Beta")
            button(mounted.container, "Clear filter").click()
            await flush()

            button(mounted.container, "board.openLoop").click()
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_loop" })
            button(mounted.container, "board.openCoordinator").click()
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_parent" })

            loopValue = loopInfo({ session: "ses_current", parent: "ses_parent" })
            button(mounted.container, "board.refresh").click()
            await flush()
            expect(hasButton(mounted.container, "board.returnCoordinator")).toBe(true)
            button(mounted.container, "board.returnCoordinator").click()
            expect(harness.tabs).toContainEqual({ server: "srv_1", id: "ses_parent" })

            const openLoop = button(mounted.container, "board.openLoop")
            const openCoordinator = button(mounted.container, "board.returnCoordinator")
            loopValue = loopInfo({})
            button(mounted.container, "board.refresh").click()
            await flush()
            expect(hasButton(mounted.container, "board.openLoop")).toBe(false)
            openLoop.click()
            openCoordinator.click()
        } finally {
            mounted.dispose()
        }
    })
})
