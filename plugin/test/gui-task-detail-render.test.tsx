import { describe, expect, it, vi } from "vitest"
import type { JSX } from "solid-js"
import { render } from "solid-js/web"
import { TaskDetailPanel, type ShellContext } from "../src/gui.tsx"
import type { TaskDetail, TaskLink } from "../src/gui-controller"

// State-based render microtests: each test mounts TaskDetailPanel once with
// fixed fixture inputs and checks one region, state, or nullable value.
// Collaboration tests: each test mounts the panel once and drives one rendered
// control through the injected callbacks to assert the message it sends.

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
        <div data-dialog={props.title}>
            {props.children}
            {props.footer}
        </div>
    )
}

const shell = {
    t: (key: string) => key,
    main: () => {
        throw new Error("the detail panel does not use the main bridge")
    },
    ui: { Button: FakeButton, Dialog: FakeDialog },
    dialogs: {
        alert: vi.fn(),
        prompt: vi.fn(),
        select: vi.fn(),
        confirm: vi.fn(),
    },
    toast: { show: () => ({ dismiss: vi.fn() }) },
    tabs: { open: vi.fn() },
} as unknown as ShellContext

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

function fullTaskDetail(): TaskDetail {
    return taskDetail({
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
}

function fullDetailProps(): Partial<Parameters<typeof TaskDetailPanel>[0]> {
    return {
        task: fullTaskDetail(),
        trail: [link({ id: "T-0000", title: "Dependency" }), link({ id: "T-0001", title: "Alpha", status: "blocked" })],
        canBack: true,
        dependencyTasks: [link({ id: "T-0000", title: "Dependency" })],
        childTasks: [link({ id: "T-0002", title: "Child" })],
    }
}

type DetailProps = Parameters<typeof TaskDetailPanel>[0]

function createCalls() {
    return {
        close: vi.fn(),
        refresh: vi.fn(),
        back: vi.fn(),
        trail: vi.fn(),
        actions: vi.fn(),
        openTask: vi.fn(),
    }
}

function detailView(overrides: Partial<DetailProps> = {}) {
    const calls = createCalls()
    const props: DetailProps = {
        ctx: shell,
        id: "T-0001",
        task: taskDetail(),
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
        ...overrides,
    }
    return { calls, view: () => <TaskDetailPanel {...props} /> }
}

function mountTaskDetail(overrides: Partial<DetailProps> = {}) {
    const { calls, view } = detailView(overrides)
    return { calls, mounted: mount(view) }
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
    if (!found) throw new Error(`button not found: ${text}`)
    return found
}

function hasButton(container: HTMLElement, text: string): boolean {
    return buttons(container).some((item) => item.textContent === text)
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

function minimalTask(): TaskDetail {
    return taskDetail({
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
    })
}

function nullableBase(): TaskDetail {
    return taskDetail({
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
}

describe("gui task detail render (state-based render microtests)", () => {
    it("renders the task detail loading state", () => {
        // Arrange
        const { view } = detailView({ task: null, loading: true, error: null })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Loading task…")
            expect(container.textContent).toContain("Loading task details…")
            expect(button(container, "Task actions").disabled).toBe(true)
            expect(hasButton(container, "← Back")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("renders the task detail error state", () => {
        // Arrange
        const { view } = detailView({ task: null, loading: false, error: "detail exploded" })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("detail exploded")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the cleared task detail state", () => {
        // Arrange
        const { view } = detailView({ task: null, loading: false, error: null })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Loading task…")
            expect(container.textContent).not.toContain("Loading task details…")
            expect(container.textContent).not.toContain("Raw task record")
        } finally {
            mounted.dispose()
        }
    })

    it("renders a loaded task and enables its actions", () => {
        // Arrange
        const { view } = detailView({
            task: taskDetail({ title: "Loaded", acceptance: "done" }),
        })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Loaded")
            expect(container.textContent).toContain("done")
            expect(button(container, "Task actions").disabled).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("renders blocked status, verification requirements, and approval counts", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Blocked: waiting")
            expect(container.textContent).toContain("verification required")
            expect(container.textContent).toContain("1/2 approvals")
        } finally {
            mounted.dispose()
        }
    })

    it("renders cancelled status and the verified state", () => {
        // Arrange
        const { view } = detailView({
            task: taskDetail({
                parent_id: "T-0001",
                status: "cancelled",
                blocked_reason: "obsolete",
                verify_required: true,
                verified: true,
                acceptance: " ",
                checkpoint: "",
            }),
        })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Cancelled: obsolete")
            expect(container.textContent).toContain("verified")
            expect(container.textContent).not.toContain("Acceptance criteria")
            expect(container.textContent).not.toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the acceptance criteria and checkpoint sections", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Acceptance criteria")
            expect(container.textContent).toContain("done when")
            expect(container.textContent).toContain("Checkpoint")
            expect(container.textContent).toContain("next step")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the description markdown blocks", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Description")
            expect(container.textContent).toContain("One")
            expect(container.textContent).toContain("Two")
            expect(container.textContent).toContain("Three")
            expect(container.textContent).toContain("• bullet")
            expect(container.textContent).toContain("code line")
            expect(container.textContent).toContain("plain paragraph")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the populated dependency and child sections", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Dependencies (1)")
            expect(container.textContent).toContain("Children (1)")
            expect(container.textContent).toContain("Dependency")
            expect(container.textContent).toContain("Child")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the populated reviews section", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Reviews")
            expect(container.textContent).toContain("needs work")
            expect(container.textContent).toContain("file.ts:1")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the populated verification section", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Verification")
            expect(container.textContent).toContain("PASS")
            expect(container.textContent).toContain("FAIL")
            expect(container.textContent).toContain("failure log")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the remote sync reference", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Remote sync")
            expect(container.textContent).toContain("#42")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the delivery section with stack details", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Delivery")
            expect(container.textContent).toContain("base fleet/T-0000 · stack T-0000 #2")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the activity section", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Activity")
            expect(container.textContent).toContain("system")
            expect(container.textContent).toContain("worker")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the raw task record disclosure", () => {
        // Arrange
        const { view } = detailView(fullDetailProps())

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Raw task record")
        } finally {
            mounted.dispose()
        }
    })

    it("renders an empty dependencies section", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("No dependencies.")
        } finally {
            mounted.dispose()
        }
    })

    it("renders an empty children section", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("No children.")
        } finally {
            mounted.dispose()
        }
    })

    it("renders an empty reviews section", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("No reviews recorded.")
        } finally {
            mounted.dispose()
        }
    })

    it("renders an empty verification section", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("No verification recorded.")
        } finally {
            mounted.dispose()
        }
    })

    it("renders an empty activity section", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("No activity recorded.")
        } finally {
            mounted.dispose()
        }
    })

    it("renders metadata placeholders for missing optional fields", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("—")
        } finally {
            mounted.dispose()
        }
    })

    it("renders grouped metadata from the shared model without delivery duplicates", () => {
        // Arrange
        const { view } = detailView({ task: fullTaskDetail() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            const headings = [...container.querySelectorAll("span")]
                .map((element) => element.textContent)
                .filter((text) => text === "Task" || text === "Timeline" || text === "Code" || text === "Tracking")
            expect(headings).toEqual(["Task", "Timeline", "Code", "Tracking"])
            expect(container.textContent).toContain("Priority")
            expect(container.textContent).toContain("Remote reference")
            expect(container.textContent).not.toContain("PR/MR")
            expect(container.textContent).not.toContain("PR review")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the risk metadata value with the shared semantic risk tone", () => {
        // Arrange
        const { view } = detailView({ task: taskDetail({ risk: "risky" }) })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            expect(divByText(mounted.container, "risky").style.color).toBe("var(--text-danger, #e06c75)")
        } finally {
            mounted.dispose()
        }
    })

    it("hides optional sections when the task omits them", () => {
        // Arrange
        const { view } = detailView({ task: minimalTask() })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).not.toContain("Description")
            expect(container.textContent).not.toContain("Acceptance criteria")
            expect(container.textContent).not.toContain("Checkpoint")
            expect(container.textContent).not.toContain("Remote sync")
            expect(container.textContent).not.toContain("Delivery")
        } finally {
            mounted.dispose()
        }
    })

    it("hides the back control when there is no prior trail", () => {
        // Arrange
        const { view } = detailView({
            trail: [link({ id: "T-0001" })],
            canBack: false,
        })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(hasButton(container, "← Back")).toBe(false)
        } finally {
            mounted.dispose()
        }
    })

    it("marks the refresh control busy while a task is loading", () => {
        // Arrange
        const { view } = detailView({ loading: true })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(button(container, "Refresh").dataset.busy).toBe("true")
        } finally {
            mounted.dispose()
        }
    })

    it("reads a description that becomes undefined after its first read", () => {
        // Arrange
        let bodyReads = 0
        const base = nullableBase()
        const guarded: TaskDetail = {
            ...base,
            get body() {
                bodyReads += 1
                return bodyReads === 1 ? "# Body" : undefined
            },
        }
        const { view } = detailView({ task: guarded })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Blocked: waiting")
            expect(container.textContent).toContain("Description")
            expect(container.textContent).toContain("Acceptance criteria")
            expect(container.textContent).toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("reads reviews that become undefined after their first read", () => {
        // Arrange
        let reviewReads = 0
        const base = nullableBase()
        const guarded: TaskDetail = {
            ...base,
            get reviews() {
                reviewReads += 1
                return reviewReads === 1 ? base.reviews : undefined
            },
        }
        const { view } = detailView({ task: guarded })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Blocked: waiting")
            expect(container.textContent).toContain("Reviews")
            expect(container.textContent).toContain("Acceptance criteria")
            expect(container.textContent).toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("reads verifications that become undefined after their first read", () => {
        // Arrange
        let verificationReads = 0
        const base = nullableBase()
        const guarded: TaskDetail = {
            ...base,
            get verifications() {
                verificationReads += 1
                return verificationReads === 1 ? base.verifications : undefined
            },
        }
        const { view } = detailView({ task: guarded })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Blocked: waiting")
            expect(container.textContent).toContain("Verification")
            expect(container.textContent).toContain("Acceptance criteria")
            expect(container.textContent).toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("reads events that become undefined after their first read", () => {
        // Arrange
        let eventReads = 0
        const base = nullableBase()
        const guarded: TaskDetail = {
            ...base,
            get events() {
                eventReads += 1
                return eventReads === 1 ? base.events : undefined
            },
        }
        const { view } = detailView({ task: guarded })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const { container } = mounted
            expect(container.textContent).toContain("Blocked: waiting")
            expect(container.textContent).toContain("Activity")
            expect(container.textContent).toContain("Acceptance criteria")
            expect(container.textContent).toContain("Checkpoint")
        } finally {
            mounted.dispose()
        }
    })

    it("guards detail metadata when the task clears during a render pass", () => {
        // Arrange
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
        const calls = createCalls()
        const props = {
            ctx: shell,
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

        // Act
        const mounted = mount(() => TaskDetailPanel(props))
        try {
            // Assert
            expect(mounted.container.textContent).toContain("Blocked: waiting")
            expect(blockedReads).toBeGreaterThanOrEqual(2)
        } finally {
            mounted.dispose()
        }
    })
})

describe("gui task detail controls (collaboration tests)", () => {
    it("closes the task detail from its close control", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail()
        try {
            // Act
            button(mounted.container, "Close").click()

            // Assert
            expect(calls.close).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("refreshes the task detail from its refresh control", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail()
        try {
            // Act
            button(mounted.container, "Refresh").click()

            // Assert
            expect(calls.refresh).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("opens task actions from the task actions control", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail()
        try {
            // Act
            button(mounted.container, "Task actions").click()

            // Assert
            expect(calls.actions).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("invokes the task actions handler while the task is still loading", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({ task: null, loading: true })
        try {
            // Act
            invokeButton(button(mounted.container, "Task actions"))

            // Assert
            expect(calls.actions).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("returns to the previous task from the back control", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({ canBack: true })
        try {
            // Act
            button(mounted.container, "← Back").click()

            // Assert
            expect(calls.back).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("jumps to a prior task from the detail trail breadcrumb", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail(fullDetailProps())
        try {
            // Act
            divByText(mounted.container, "T-0000", (element) => element.style.textDecoration === "underline").click()

            // Assert
            expect(calls.trail).toHaveBeenCalledWith("T-0000", 0)
        } finally {
            mounted.dispose()
        }
    })

    it("opens the parent task from its metadata link", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({
            task: taskDetail({ parent_id: "T-0000" }),
        })
        try {
            // Act
            divByText(mounted.container, "T-0000", (element) => element.style.textDecoration === "underline").click()

            // Assert
            expect(calls.openTask).toHaveBeenCalledWith("T-0000")
        } finally {
            mounted.dispose()
        }
    })

    it("opens a dependency task from its link card", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail(fullDetailProps())
        try {
            // Act
            clickableCard(mounted.container, "Dependency").click()

            // Assert
            expect(calls.openTask).toHaveBeenCalledWith("T-0000")
        } finally {
            mounted.dispose()
        }
    })

    it("opens a child task from its link card", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail(fullDetailProps())
        try {
            // Act
            clickableCard(mounted.container, "Child").click()

            // Assert
            expect(calls.openTask).toHaveBeenCalledWith("T-0002")
        } finally {
            mounted.dispose()
        }
    })

    it("does not open the current task from its own parent metadata value", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({
            task: taskDetail({
                parent_id: "T-0001",
                status: "cancelled",
                blocked_reason: "obsolete",
                verify_required: true,
                verified: true,
                acceptance: " ",
                checkpoint: "",
            }),
        })
        const parentValue = divByText(mounted.container, "T-0001", (element) => element.style.textDecoration === "")
        try {
            // Act
            parentValue.click()

            // Assert
            expect(calls.openTask).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("renders the modal presentation as a fixed backdrop card by default", () => {
        // Arrange
        const { view } = detailView()

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const backdrop = mounted.container.firstElementChild as HTMLElement
            expect(backdrop.style.position).toBe("fixed")
            expect((backdrop.firstElementChild as HTMLElement).style.width).toBe("820px")
        } finally {
            mounted.dispose()
        }
    })

    it("renders the inline presentation inside its host without a fixed backdrop", () => {
        // Arrange
        const { view } = detailView({ presentation: "inline" })

        // Act
        const mounted = mount(view)
        try {
            // Assert
            const host = mounted.container.firstElementChild as HTMLElement
            expect(host.style.position).toBe("absolute")
            expect(host.style.background).not.toContain("rgba")
            expect((host.firstElementChild as HTMLElement).style.width).toBe("100%")
            expect(mounted.container.querySelector("[style*='fixed']")).toBeNull()
            expect(hasButton(mounted.container, "Close")).toBe(true)
        } finally {
            mounted.dispose()
        }
    })

    it("closes the inline presentation from its Close control", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({ presentation: "inline" })
        try {
            // Act
            invokeButton(button(mounted.container, "Close"))

            // Assert
            expect(calls.close).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("does not close the inline presentation when its host is clicked", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail({ presentation: "inline" })
        try {
            // Act
            ;(mounted.container.firstElementChild as HTMLElement).click()

            // Assert
            expect(calls.close).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })

    it("closes the modal presentation when its backdrop is clicked", () => {
        // Arrange
        const { calls, mounted } = mountTaskDetail()
        try {
            // Act
            ;(mounted.container.firstElementChild as HTMLElement).click()

            // Assert
            expect(calls.close).toHaveBeenCalledTimes(1)
        } finally {
            mounted.dispose()
        }
    })

    it("opens no dialog when the inline presentation shows a back control", () => {
        // Arrange
        const open = vi.fn()
        const { calls, mounted } = mountTaskDetail({
            presentation: "inline",
            canBack: true,
            ctx: { ...shell, dialogs: { ...shell.dialogs, open } } as unknown as ShellContext,
        })
        try {
            // Act
            invokeButton(button(mounted.container, "← Back"))

            // Assert
            expect(calls.back).toHaveBeenCalledTimes(1)
            expect(open).not.toHaveBeenCalled()
        } finally {
            mounted.dispose()
        }
    })
})
