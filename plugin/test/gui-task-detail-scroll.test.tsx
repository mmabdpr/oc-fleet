import { describe, expect, it, vi } from "vitest"
import { render } from "solid-js/web"
import { TaskDetailPanel, type ShellContext } from "../src/gui.tsx"
import type { TaskDetail } from "../src/gui-controller"

// Layout-contract microtests: the task detail body must be the single vertical
// scroller in every layout, with every ancestor bounded so long content
// overflows the body (and scrolls) instead of squashing or escaping the panel.

const shell = {
    t: (key: string) => key,
    ui: {
        Button: (props: { children?: unknown }) => <button type="button">{props.children as string}</button>,
        Dialog: () => null,
    },
    dialogs: { alert: vi.fn(), prompt: vi.fn(), select: vi.fn(), confirm: vi.fn() },
    toast: { show: () => ({ dismiss: vi.fn() }) },
    tabs: { open: vi.fn() },
} as unknown as ShellContext

function longTask(): TaskDetail {
    const lines = Array.from({ length: 200 }, (_, index) => `line ${index}`).join("\n")
    return {
        id: "T-0001",
        title: "Long task",
        status: "doing",
        touches: [],
        size: "S",
        risk: "standard",
        priority: 50,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 1,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        body: `\`\`\`\n${lines}\n\`\`\``,
        acceptance: lines,
    }
}

function mountLayout(presentation: "modal" | "inline") {
    const container = document.createElement("div")
    document.body.append(container)
    const dispose = render(
        () => (
            <TaskDetailPanel
                ctx={shell}
                presentation={presentation}
                id="T-0001"
                task={longTask()}
                loading={false}
                error={null}
                onClose={vi.fn()}
                onRefresh={vi.fn()}
                onBack={vi.fn()}
                canBack={false}
                trail={[]}
                onTrail={vi.fn()}
                childTasks={[]}
                dependencyTasks={[]}
                onActions={vi.fn()}
                onOpenTask={vi.fn()}
            />
        ),
        container,
    )
    return { container, dispose }
}

function scrollers(container: HTMLElement): HTMLElement[] {
    return [...container.querySelectorAll<HTMLElement>("div")].filter((element) => {
        const y = element.style.overflowY || element.style.overflow
        return y === "auto" || y === "scroll"
    })
}

const layouts = [
    { layout: "side", presentation: "inline" },
    { layout: "popup", presentation: "modal" },
    { layout: "inbox", presentation: "inline" },
] as const

describe.each(layouts)("task detail scroll contract in the $layout layout", ({ presentation }) => {
    it("renders exactly one vertical scroll container", () => {
        // Arrange
        const mounted = mountLayout(presentation)
        try {
            // Act
            const found = scrollers(mounted.container)

            // Assert
            expect(found).toHaveLength(1)
        } finally {
            mounted.dispose()
        }
    })

    it("lets the scroll body shrink and scroll instead of growing the panel", () => {
        // Arrange
        const mounted = mountLayout(presentation)
        try {
            // Act
            const body = scrollers(mounted.container)[0]

            // Assert
            expect(body.style.overflowY).toBe("auto")
            expect(body.style.minHeight).toBe("0px")
        } finally {
            mounted.dispose()
        }
    })

    it("keeps long sections at content height so they overflow the body", () => {
        // Arrange
        const mounted = mountLayout(presentation)
        try {
            // Act
            const body = scrollers(mounted.container)[0]

            // Assert
            expect(body.style.display).not.toBe("flex")
            expect(body.style.gridAutoRows).toBe("max-content")
        } finally {
            mounted.dispose()
        }
    })

    it("bounds every ancestor of the scroll body with hidden overflow", () => {
        // Arrange
        const mounted = mountLayout(presentation)
        try {
            // Act
            const body = scrollers(mounted.container)[0]
            const ancestors: HTMLElement[] = []
            for (let node = body.parentElement; node && node !== mounted.container; node = node.parentElement) {
                ancestors.push(node)
            }

            // Assert
            expect(ancestors).toHaveLength(2)
            expect(ancestors.map((element) => element.style.overflow)).toEqual(["hidden", "hidden"])
        } finally {
            mounted.dispose()
        }
    })
})
