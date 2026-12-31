// State-based unit tests and contract tests for the visual layout analyzers,
// baseline comparison, SVG rendering, and deterministic board fixture states.
// The true external-boundary visual checks live in visual-regression.test.tsx.

import { mkdir, mkdtemp, readFile, rm, stat, symlink, writeFile } from "node:fs/promises"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { describe, expect, it } from "vitest"
import { createBoardDataPort, createWorkflowBoardPort } from "./harness/board-data.ts"
import {
    diffDesignTokens,
    GUI_DESIGN_TOKEN_EXPRESSION,
    type DesignTokenBaseline,
    type DesignTokenValue,
} from "./harness/design-tokens.ts"
import {
    analyzeGuiLayout,
    analyzeTuiLayout,
    GUI_GEOMETRY_EXPRESSION,
    normalizeTuiFrame,
    renderTerminalFrameSvg,
    type TuiLayoutOptions,
    type VisualElement,
    type VisualGeometry,
    type VisualRect,
} from "./harness/visual-layout.ts"
import {
    diffGuiBaseline,
    diffTuiBaseline,
    guiLayoutBaseline,
    type GuiLayoutBaseline,
} from "./harness/visual-baseline.ts"
import {
    collectBaselineEntries,
    createReviewManifest,
    diffReviewManifest,
    hashBaselineBytes,
    normalizeBaselineReviewNote,
    type BaselineReviewEntry,
    type BaselineReviewManifest,
} from "./harness/visual-review.ts"

function box(x: number, y: number, width: number, height: number): VisualRect {
    return { x, y, width, height }
}

function element(
    key: string,
    role: string,
    rect: VisualRect,
    parentKey?: string,
    overrides: Partial<VisualElement> = {},
): VisualElement {
    return {
        key,
        role,
        parentKey,
        rect,
        scrollWidth: rect.width,
        clientWidth: rect.width,
        scrollHeight: rect.height,
        clientHeight: rect.height,
        ...overrides,
    }
}

function geometry(elements: VisualElement[], overrides: Partial<VisualGeometry> = {}): VisualGeometry {
    return {
        viewport: { width: 1000, height: 800 },
        document: { scrollWidth: 1000, clientWidth: 1000 },
        elements,
        ...overrides,
    }
}

function cleanBoardGeometry(): VisualElement[] {
    return [
        element("host-panel", "div", box(0, 0, 623, 600)),
        element("fleet-panel", "col", box(9, 9, 605, 582), "host-panel"),
        element("fleet-title", "text", box(21, 21, 80, 20), "fleet-panel", { text: "Fleet board" }),
        element("fleet-columns", "row", box(21, 60, 581, 500), "fleet-panel", {
            scrollWidth: 1800,
            clientWidth: 581,
            overflowX: "auto",
            overflowY: "hidden",
            flexWrap: "nowrap",
        }),
        element("fleet-column-backlog", "col", box(21, 60, 230, 300), "fleet-columns"),
        element("fleet-column-header-backlog", "row", box(29, 69, 214, 24), "fleet-column-backlog"),
        element("fleet-column-cards-backlog", "col", box(29, 100, 214, 250), "fleet-column-backlog", {
            overflowY: "auto",
        }),
        element("fleet-column-title-backlog", "text", box(29, 69, 60, 20), "fleet-column-header-backlog", {
            text: "Backlog",
        }),
        element("fleet-sort-backlog", "button", box(135, 69, 60, 24), "fleet-column-header-backlog", {
            text: "Last changed",
        }),
        element("fleet-column-count-backlog", "text", box(211, 69, 12, 20), "fleet-column-header-backlog", {
            text: "3",
        }),
        element("fleet-card-T-0101", "col", box(29, 100, 214, 90), "fleet-column-cards-backlog"),
        element("fleet-card-title-T-0101", "text", box(36, 107, 120, 20), "fleet-card-T-0101", {
            text: "Backlog alpha",
        }),
        element("fleet-column-ready", "col", box(259, 60, 230, 300), "fleet-columns"),
        element("fleet-column-header-ready", "row", box(267, 69, 214, 24), "fleet-column-ready"),
        element("fleet-column-cards-ready", "col", box(267, 100, 214, 250), "fleet-column-ready", {
            overflowY: "auto",
        }),
        element("fleet-column-title-ready", "text", box(267, 69, 40, 20), "fleet-column-header-ready", {
            text: "Ready",
        }),
        element("fleet-column-count-ready", "text", box(469, 69, 12, 20), "fleet-column-header-ready", {
            text: "0",
        }),
    ]
}

describe("GUI layout analyzer", () => {
    it("accepts a clean board geometry and tolerates one pixel of rounding", () => {
        // Arrange
        const geometryUnderTest = geometry(cleanBoardGeometry())

        // Act
        const violations = analyzeGuiLayout(geometryUnderTest)

        // Assert
        expect(violations).toEqual([])
    })

    it.each([undefined, "", "   ", "\u200b", "\ufeff\u2060", "\u00a0"])(
        "reports an empty chip element with text %j",
        (text) => {
            // Arrange
            const elements = [
                ...cleanBoardGeometry(),
                element("fleet-card-badge-risk-T-0101", "row", box(100, 107, 20, 14), "fleet-card-T-0101", { text }),
            ]

            // Act
            const violations = analyzeGuiLayout(geometry(elements))

            // Assert
            expect(violations).toContainEqual({
                rule: "empty-chip",
                key: "fleet-card-badge-risk-T-0101",
                message: "chip renders as an empty bordered rectangle",
            })
        },
    )

    it("accepts a chip element that has text", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-card-badge-risk-T-0101", "row", box(100, 107, 40, 14), "fleet-card-T-0101", {
                text: "risky",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports a task detail rendered outside the host task dialog overlay", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-detail", "col", box(21, 400, 581, 200), "fleet-panel"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "task-detail-overlay",
            key: "fleet-detail",
            message: "task detail must render inside the host task dialog overlay",
        })
    })

    it("reports a task detail inside the task dialog but outside its frame", () => {
        // Arrange
        const elements = [
            element("host-dialog-task", "div", box(0, 0, 1000, 800)),
            element("fleet-detail", "col", box(100, 100, 600, 300), "host-dialog-task"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "task-detail-overlay",
            key: "fleet-detail",
            message: "task detail must render inside the host task dialog overlay",
        })
    })

    it("accepts a task detail rendered inside the task dialog frame", () => {
        // Arrange
        const elements = [
            element("host-dialog-task", "div", box(0, 0, 1000, 800)),
            element("host-dialog-task-frame", "div", box(90, 100, 820, 500), "host-dialog-task"),
            element("fleet-detail", "col", box(106, 116, 788, 300), "host-dialog-task-frame"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports a column row that does not scroll horizontally", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-columns" ? { ...entry, overflowX: "visible" } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-layout",
            key: "fleet-columns",
            message: "column row must scroll horizontally",
        })
    })

    it("reports a column row that scrolls vertically", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-columns" ? { ...entry, overflowY: "auto" } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-layout",
            key: "fleet-columns",
            message: "column row must not scroll vertically",
        })
    })

    it("reports a column whose card list does not scroll vertically", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-column-cards-ready" ? { ...entry, overflowY: "hidden" } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-layout",
            key: "fleet-column-cards-ready",
            message: "column card list must scroll vertically",
        })
    })

    it("reports a column without a card list", () => {
        // Arrange
        const elements = cleanBoardGeometry().filter((entry) => entry.key !== "fleet-column-cards-backlog")

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-layout",
            key: "fleet-column-cards-backlog",
            message: "column card list must scroll vertically",
        })
    })

    it("accepts card lists that scroll vertically with overflow scroll", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key.startsWith("fleet-column-cards-") ? { ...entry, overflowY: "scroll" } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("accepts a column row that scrolls horizontally with overflow scroll", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-columns" ? { ...entry, overflowX: "scroll" } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports wrapped columns and columns shifted onto another row", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) => {
            if (entry.key === "fleet-columns") return { ...entry, flexWrap: "wrap" }
            if (entry.key === "fleet-column-ready") return { ...entry, rect: { ...entry.rect, y: 380 } }
            return entry
        })

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-wrap",
            key: "fleet-columns",
            message: "column row must not wrap columns",
        })
        expect(violations).toContainEqual({
            rule: "column-wrap",
            key: "fleet-column-ready",
            message: "column must stay on the same row as its siblings",
        })
    })

    it("reports columns that are not ordered left to right", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-column-ready" ? { ...entry, rect: { ...entry.rect, x: 10 } } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "column-layout",
                key: "fleet-column-ready",
                message: "columns must be ordered left to right",
            }),
        )
    })

    it("accepts offscreen columns inside a horizontal scroller", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-column-done", "col", box(720, 60, 230, 300), "fleet-columns"),
            element("fleet-column-header-done", "row", box(728, 69, 214, 24), "fleet-column-done"),
            element("fleet-column-cards-done", "col", box(728, 100, 214, 250), "fleet-column-done", {
                overflowY: "auto",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports an initially visible lane that peeks past the right edge of the scroller", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-column-ready" ? { ...entry, rect: { ...entry.rect, x: 500 } } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual(expect.objectContaining({ rule: "partial-lane", key: "fleet-column-ready" }))
    })

    it("reports an initially visible lane that peeks past the left edge of the scroller", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-column-backlog" ? { ...entry, rect: { ...entry.rect, x: 10 } } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual(
            expect.objectContaining({ rule: "partial-lane", key: "fleet-column-backlog" }),
        )
    })

    it("reports content in an initially visible lane that extends past its right column edge", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-empty-backlog", "text", box(200, 100, 80, 20), "fleet-column-cards-backlog", {
                text: "No tasks",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-lane-content",
            key: "fleet-empty-backlog",
            message: "initially visible lane content extends outside its column",
        })
    })

    it("reports content in an initially visible lane that extends past its left column edge", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-empty-backlog", "text", box(5, 100, 10, 20), "fleet-column-cards-backlog", {
                text: "No tasks",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-lane-content",
            key: "fleet-empty-backlog",
            message: "initially visible lane content extends outside its column",
        })
    })

    it("reports horizontally overflowing content in an initially visible lane", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-empty-backlog", "text", box(29, 100, 100, 20), "fleet-column-cards-backlog", {
                text: "A long clipped message",
                scrollWidth: 200,
                clientWidth: 100,
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-lane-content",
            key: "fleet-empty-backlog",
            message: "initially visible lane content overflows its box horizontally",
        })
    })

    it("ignores zero-size elements inside an initially visible lane", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-hidden-width", "col", box(29, 100, 0, 20), "fleet-column-cards-backlog"),
            element("fleet-hidden-height", "col", box(29, 100, 20, 0), "fleet-column-cards-backlog"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("skips initial-lane checks when the scroller has been scrolled sideways", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-columns" ? { ...entry, scrollLeft: 230 } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("uses the row rect width when the scroller client width is zero", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) =>
            entry.key === "fleet-columns" ? { ...entry, clientWidth: 0 } : entry,
        )

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports document, viewport, container, and child horizontal overflow", () => {
        // Arrange
        const elements = [
            element("host-panel", "div", box(0, 0, 623, 600), undefined, {
                scrollWidth: 700,
                clientWidth: 623,
            }),
            element("fleet-panel", "col", box(9, 9, 605, 582), "host-panel"),
            element("fleet-oversized", "col", box(600, 100, 100, 20), "fleet-panel"),
            element("fleet-offscreen", "col", box(990, 100, 20, 20), "fleet-panel"),
            element("fleet-hidden", "col", box(0, 0, 0, 0), "fleet-panel"),
            element("fleet-orphan", "col", box(10, 10, 20, 20), "missing-container"),
            element("fleet-detached", "col", box(10, 10, 20, 20), "host-panel"),
        ]
        const geometryUnderTest = geometry(elements, {
            document: { scrollWidth: 1400, clientWidth: 1000 },
        })

        // Act
        const violations = analyzeGuiLayout(geometryUnderTest)

        // Assert
        expect(violations).toContainEqual({
            rule: "horizontal-overflow",
            key: "document",
            message: "document scrollWidth 1400 exceeds clientWidth 1000",
        })
        expect(violations).toContainEqual(expect.objectContaining({ rule: "horizontal-overflow", key: "host-panel" }))
        expect(violations).toContainEqual(
            expect.objectContaining({ rule: "horizontal-overflow", key: "fleet-oversized" }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({ rule: "viewport-overflow", key: "fleet-offscreen" }),
        )
        expect(violations.some((violation) => violation.key === "fleet-hidden")).toBe(false)
        expect(violations.some((violation) => violation.key === "fleet-orphan")).toBe(false)
        expect(violations.some((violation) => violation.key === "fleet-detached")).toBe(false)
    })

    it("accepts lane strip items clipped by a single horizontally scrollable row", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-lanes", "row", box(21, 42, 581, 16), "fleet-panel", {
                scrollWidth: 900,
                clientWidth: 581,
                overflowX: "auto",
                overflowY: "hidden",
                flexWrap: "nowrap",
            }),
            element("fleet-lane-backlog", "text", box(21, 42, 100, 16), "fleet-lanes"),
            element("fleet-lane-archived", "text", box(810, 42, 80, 16), "fleet-lanes"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("accepts column headers whose title, sort, flip, and count share one row", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry(),
            element("fleet-sort-flip-backlog", "button", box(195, 69, 16, 24), "fleet-column-header-backlog", {
                text: "↓",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toEqual([])
    })

    it("reports column header controls wrapped onto another row", () => {
        // Arrange
        const elements = cleanBoardGeometry().map((entry) => {
            if (entry.key === "fleet-column-header-backlog") {
                return { ...entry, rect: box(29, 69, 214, 48) }
            }
            if (entry.key === "fleet-column-count-backlog") {
                return { ...entry, rect: box(211, 97, 12, 20) }
            }
            return entry
        })

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-header-wrap",
            key: "fleet-column-header-backlog",
            message: "column header controls must share one header row",
        })
    })

    it("reports a column header whose flip control wraps onto another row", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry().map((entry) =>
                entry.key === "fleet-column-header-backlog" ? { ...entry, rect: box(29, 69, 214, 52) } : entry,
            ),
            element("fleet-sort-flip-backlog", "button", box(190, 97, 16, 24), "fleet-column-header-backlog", {
                text: "↓",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-header-wrap",
            key: "fleet-column-header-backlog",
            message: "column header controls must share one header row",
        })
    })

    it("reports a column header whose tag control wraps onto another row", () => {
        // Arrange
        const elements = [
            ...cleanBoardGeometry().map((entry) =>
                entry.key === "fleet-column-header-backlog" ? { ...entry, rect: box(29, 69, 214, 52) } : entry,
            ),
            element("fleet-tag-backlog", "button", box(60, 97, 24, 24), "fleet-column-header-backlog", {
                text: "#",
            }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "column-header-wrap",
            key: "fleet-column-header-backlog",
            message: "column header controls must share one header row",
        })
    })

    it("reports clipped columns and clipped or missing column headers", () => {
        // Arrange
        const elements = [
            element("host-panel", "div", box(0, 0, 623, 600)),
            element("fleet-column-backlog", "col", box(20, 20, 280, 300), "host-panel", {
                scrollWidth: 320,
                clientWidth: 280,
            }),
            element("fleet-column-header-backlog", "row", box(30, 30, 262, 24), "fleet-column-backlog", {
                scrollWidth: 300,
                clientWidth: 262,
            }),
            element("fleet-column-title-backlog", "text", box(30, 30, 60, 20), "fleet-column-header-backlog", {
                scrollWidth: 80,
                clientWidth: 60,
            }),
            element("fleet-sort-backlog", "button", box(250, 30, 80, 24), "fleet-column-header-backlog"),
            element("fleet-column-ready", "col", box(320, 20, 280, 300), "host-panel"),
            element("fleet-column-header-ready", "row", box(330, 30, 262, 24), "fleet-column-ready", {
                scrollWidth: 280,
                clientWidth: 262,
            }),
            element("fleet-column-doing", "col", box(20, 340, 280, 100), "host-panel"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-column-backlog",
                message: "column content overflows horizontally",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-column-header-backlog",
                message: "column header content overflows horizontally",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-sort-backlog",
                message: "column header control is clipped",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-column-title-backlog",
                message: "column header control overflows horizontally",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-column-header-ready",
                message: "column header content overflows horizontally",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "clipped-column",
                key: "fleet-column-header-doing",
                message: "column header is missing",
            }),
        )
    })

    it("reports cards spilling outside their bounds and overlapping columns or cards", () => {
        // Arrange
        const elements = [
            element("host-panel", "div", box(0, 0, 700, 700)),
            element("fleet-column-backlog", "col", box(20, 20, 280, 300), "host-panel"),
            element("fleet-column-ready", "col", box(250, 20, 280, 300), "host-panel"),
            element("fleet-card-T-0101", "col", box(30, 100, 260, 90), "fleet-column-backlog", {
                scrollWidth: 280,
                clientWidth: 260,
            }),
            element("fleet-card-title-T-0101", "text", box(37, 107, 300, 20), "fleet-card-T-0101", {
                scrollWidth: 320,
                clientWidth: 300,
            }),
            element("fleet-card-T-0102", "col", box(30, 150, 260, 90), "fleet-column-backlog", {
                scrollHeight: 120,
                clientHeight: 90,
            }),
            element("fleet-card-T-0103", "col", box(400, 100, 260, 90), "fleet-column-ready"),
            element("fleet-card-T-0104", "col", box(30, 250, 260, 90), "fleet-column-backlog"),
            element("fleet-card-T-0105", "col", box(280, 260, 260, 90)),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "card-spill",
                key: "fleet-card-T-0101",
                message: "card content spills outside the card box",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "card-spill",
                key: "fleet-card-title-T-0101",
                message: "card text spills outside the card bounds",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "card-spill",
                key: "fleet-card-title-T-0101",
                message: "card text overflows its box horizontally",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "card-spill",
                key: "fleet-card-T-0102",
                message: "card content spills outside the card box",
            }),
        )
        expect(violations).toContainEqual(
            expect.objectContaining({
                rule: "card-spill",
                key: "fleet-card-T-0103",
                message: "card extends outside its column",
            }),
        )
        expect(violations.some((violation) => violation.key === "fleet-card-T-0104")).toBe(false)
        expect(violations.some((violation) => violation.key === "fleet-card-T-0105")).toBe(false)
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "fleet-column-backlog+fleet-column-ready",
            message: "columns overlap",
        })
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "fleet-card-T-0101+fleet-card-T-0102",
            message: "cards overlap",
        })
    })

    it("reports overlapping controls and text while ignoring nested elements", () => {
        // Arrange
        const elements = [
            element("host-panel", "div", box(0, 0, 500, 400)),
            element("fleet-refresh", "button", box(10, 10, 80, 24), "host-panel", { text: "Refresh" }),
            element("fleet-switch", "button", box(70, 10, 80, 24), "host-panel", { text: "Switch" }),
            element("fleet-label", "text", box(10, 50, 60, 20), "host-panel", { text: "Label" }),
            element("fleet-nested-label", "text", box(10, 50, 60, 20), "fleet-refresh", { text: "Nested" }),
            element("fleet-label-a", "text", box(200, 10, 40, 20), "fleet-refresh-b", { text: "Inner" }),
            element("fleet-refresh-b", "button", box(200, 10, 60, 24), "host-panel", { text: "Outer" }),
            element("host-select-dialog", "div", box(100, 100, 200, 200)),
            element("host-select-title", "text", box(110, 110, 80, 20), "host-select-dialog", { text: "Sort" }),
            element("host-select-option-0", "button", box(110, 140, 100, 24), "host-select-dialog", {
                text: "Default",
            }),
            element("host-select-option-1", "button", box(150, 140, 100, 24), "host-select-dialog", {
                text: "Priority",
            }),
            element("fleet-zero", "text", box(0, 0, 0, 0), "host-panel"),
            element("fleet-roleless", "col", box(10, 10, 80, 24), "host-panel"),
            element("fleet-outside", "text", box(900, 10, 20, 20)),
            element("host-dialog-board", "div", box(0, 0, 100, 100)),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "fleet-refresh+fleet-switch",
            message: "controls or text overlap",
        })
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "fleet-label+fleet-nested-label",
            message: "controls or text overlap",
        })
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "host-select-option-0+host-select-option-1",
            message: "controls or text overlap",
        })
        expect(violations.some((violation) => violation.key === "fleet-refresh+fleet-nested-label")).toBe(false)
        expect(violations.some((violation) => violation.key === "fleet-label-a+fleet-refresh-b")).toBe(false)
    })

    it("ignores clipped leaves outside a scrolling ancestor while still reporting visible overlaps", () => {
        // Arrange
        const elements = [
            element("host-panel", "div", box(0, 0, 300, 200), "missing-root"),
            element("fleet-columns", "row", box(0, 0, 300, 120), "host-panel", {
                overflowX: "auto",
                overflowY: "hidden",
            }),
            element("fleet-column-backlog", "col", box(0, 0, 100, 120), "fleet-columns", {
                overflowX: "hidden",
                overflowY: "hidden",
            }),
            element("fleet-card-T-0101", "col", box(5, 50, 90, 200), "fleet-column-backlog"),
            element("fleet-card-id-T-0101", "text", box(10, 60, 60, 18), "fleet-card-T-0101", { text: "T-0101" }),
            element("fleet-clipped-footer-sync", "text", box(10, 150, 80, 18), "fleet-card-T-0101", {
                text: "Sync",
            }),
            element("fleet-clipped-horizontal", "text", box(250, 10, 40, 18), "fleet-columns", { text: "Off" }),
            element("fleet-orphan-clipped", "text", box(10, 10, 40, 18), "missing-parent", { text: "Orphan" }),
            element("fleet-footer", "row", box(0, 140, 300, 40), "host-panel"),
            element("fleet-footer-sync", "text", box(10, 150, 80, 18), "fleet-footer", { text: "Link" }),
            element("fleet-footer-overlap", "text", box(20, 150, 80, 18), "fleet-footer", { text: "Overlap" }),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "overlap",
            key: "fleet-footer-sync+fleet-footer-overlap",
            message: "controls or text overlap",
        })
        expect(violations.some((violation) => violation.key.includes("fleet-card-id-T-0101"))).toBe(false)
        expect(violations.some((violation) => violation.key.includes("fleet-clipped-footer-sync"))).toBe(false)
        expect(violations.some((violation) => violation.key.includes("fleet-clipped-horizontal"))).toBe(false)
    })

    it("ignores children whose container element is absent and reports headers outside columns", () => {
        // Arrange
        const elements = [
            element("fleet-orphan-child", "col", box(10, 10, 20, 20), "host-panel"),
            element("fleet-column-backlog", "col", box(20, 20, 100, 100)),
            element("fleet-column-header-backlog", "row", box(200, 20, 50, 20), "fleet-column-backlog"),
        ]

        // Act
        const violations = analyzeGuiLayout(geometry(elements))

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-column",
            key: "fleet-column-header-backlog",
            message: "column header extends outside its column",
        })
        expect(violations.some((violation) => violation.key === "fleet-orphan-child")).toBe(false)
    })

    it("provides the browser geometry expression used by the real Desktop path", () => {
        // Arrange
        const expression = GUI_GEOMETRY_EXPRESSION

        // Act
        const containsProbe = expression.includes("querySelectorAll") && expression.includes("getBoundingClientRect")

        // Assert
        expect(containsProbe).toBe(true)
    })
})

function laneFill(content: string): string {
    return ` ${content.padEnd(35, " ").slice(0, 35)} `
}

function laneHeader(title: string, count: number, direction = "Desc ↓"): string {
    return laneFill(`${title} ${direction} Last changed ${count}`)
}

function topologicalLaneHeader(title: string, count: number): string {
    return laneFill(`${title} Topological sort ${count}`)
}

function panelRow(segments: readonly string[], cols = 80): string {
    return ` ${segments.join(" ")}`.padEnd(cols, " ").slice(0, cols)
}

function cleanPanelFrame(): string {
    return [
        " Fleet board  [ view: panel ]  [ close ]  /repo",
        "",
        panelRow([laneHeader("Backlog", 3), laneHeader("Ready", 1)]),
        panelRow([laneFill("▌ ◌ T-0102  Backlog beta"), laneFill("  ○ T-0202  Ready beta")]),
        panelRow([laneFill("  P30 · S · standard"), laneFill("  P30 · S · standard")]),
        panelRow([laneFill("  backlog"), laneFill("  ready")]),
        panelRow([laneFill(""), laneFill("")]),
        " ↑↓ task · ←→ lane · enter open · a actions",
        " [ close ]",
    ].join("\n")
}

function clippedLeftPanelFrame(): string {
    const clipped = (content: string) => `${content.padEnd(35, " ").slice(0, 35)} `
    return [
        " Fleet board  [ view: panel ]  [ close ]  /repo",
        "",
        `${clipped("Backlog Desc ↓ Last changed 3")} ${laneHeader("Ready", 1)}`.padEnd(80),
        `${clipped("▌ ◌ T-0102  Backlog beta")} ${laneFill("  ○ T-0202  Ready beta")}`.padEnd(80),
        `${clipped("  P30 · S · standard")} ${laneFill("  P30 · S · standard")}`.padEnd(80),
        " ↑↓ task · ←→ lane · enter open · a actions",
        " [ close ]",
    ].join("\n")
}

function clippedRightPanelFrame(): string {
    const segments = (left: string, middle: string, right: string) =>
        panelRow([laneFill(left), laneFill(middle), laneFill(right)], 102)
    return [
        " Fleet board  [ view: panel ]  [ close ]  /repo",
        "",
        segments("Backlog Desc ↓ Last changed 3", "Ready Desc ↓ Last changed 1", "In progress Desc ↓ Last changed 0"),
        segments("▌ ◌ T-0102  Backlog beta", "  ○ T-0202  Ready beta", "  ◐ T-0301  Working beta"),
        segments("  P30 · S · standard", "  P30 · S · standard", "  P30 · S · standard"),
        " ↑↓ task · ←→ lane · enter open · a actions",
        " [ close ]",
    ].join("\n")
}

function cleanPopupFrame(): string {
    const pad = "   "
    const width = 50
    const border = (left: string, right: string) => `${pad}${left}${"─".repeat(width - 2)}${right}`
    const inner = (text: string) => `${pad}│${text.padEnd(width - 2, " ").slice(0, width - 2)}│`
    return [
        `${" ".repeat(30)}[ host panel: fullscreen ]`,
        "",
        border("┌", "┐"),
        inner(" Fleet board  [ view: popup ]  [ close ]"),
        inner(" [ refresh ] [ actions ]"),
        border("└", "┘"),
        "",
    ].join("\n")
}

function cleanNarrowPopupFrame(): string {
    const width = 40
    const border = (left: string, right: string) => `${left}${"─".repeat(width - 2)}${right}`
    const inner = (text: string) => `│${text.padEnd(width - 2, " ").slice(0, width - 2)}│`
    return [
        " [ host panel: fullscreen ]",
        "",
        border("┌", "┐"),
        inner(" Fleet board  [ view: popup ]  [ close ]"),
        inner(" [ refresh ] [ actions ]"),
        border("└", "┘"),
    ].join("\n")
}

const panelLayoutOptions: TuiLayoutOptions = { cols: 80, rows: 12, viewMode: "panel" }
const populatedPanelOptions: TuiLayoutOptions = { ...panelLayoutOptions, expectCards: true }
const popupLayoutOptions: TuiLayoutOptions = { cols: 60, rows: 8, viewMode: "popup" }

const cleanTuiCases: Array<{ name: string; frame: string; options: TuiLayoutOptions }> = [
    {
        name: "panel",
        frame: cleanPanelFrame(),
        options: populatedPanelOptions,
    },
    {
        name: "popup",
        frame: cleanPopupFrame(),
        options: { cols: 60, rows: 8, viewMode: "popup" },
    },
    {
        name: "overlay",
        frame: cleanPanelFrame(),
        options: { ...populatedPanelOptions, overlay: true },
    },
    {
        name: "150x45 panel",
        frame: cleanPanelFrame(),
        options: { cols: 150, rows: 45, viewMode: "panel", expectCards: true },
    },
    {
        name: "80x50 panel",
        frame: cleanPanelFrame(),
        options: { cols: 80, rows: 50, viewMode: "panel", expectCards: true },
    },
    {
        name: "fixed-direction topological panel",
        frame: cleanPanelFrame()
            .split("\n")
            .map((line, index) =>
                index === 2 ? panelRow([topologicalLaneHeader("Backlog", 3), topologicalLaneHeader("Ready", 1)]) : line,
            )
            .join("\n"),
        options: populatedPanelOptions,
    },
    {
        name: "narrow popup",
        frame: cleanNarrowPopupFrame(),
        options: { cols: 40, rows: 14, viewMode: "popup" },
    },
]

describe("TUI layout analyzer", () => {
    it.each(cleanTuiCases)("accepts a clean $name frame", ({ frame, options }) => {
        // Arrange
        const input = { frame, options }

        // Act
        const violations = analyzeTuiLayout(input.frame, input.options)

        // Assert
        expect(violations).toEqual([])
    })

    it("accepts a clean borderless panel without expected cards", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n").slice(0, 3).concat(" ↑↓ task · ←→ lane", " [ close ]")
        const frame = lines.join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, panelLayoutOptions)

        // Assert
        expect(violations).toEqual([])
    })

    it("reports frame and row overflow before skipping overlay boxes", () => {
        // Arrange
        const frame = ["x".repeat(10), "second line", "third line", "fourth line"].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, {
            cols: 5,
            rows: 2,
            viewMode: "panel",
            overlay: true,
        })

        // Assert
        expect(violations).toContainEqual({
            rule: "frame-overflow",
            key: "frame",
            message: "frame has 4 rows, exceeding 2",
        })
        expect(violations).toContainEqual({
            rule: "horizontal-overflow",
            key: "row-0",
            message: "row width 10 exceeds 5 columns",
        })
        expect(violations.some((violation) => violation.rule === "border-overlap")).toBe(false)
    })

    it.each([
        {
            name: "a missing header",
            mutate: (lines: string[]) => {
                lines[0] = " plain header"
                return lines.join("\n")
            },
            expected: {
                rule: "header-defect",
                key: "panel",
                message: "panel header is missing",
            },
        },
        {
            name: "a missing view control in the header",
            mutate: (lines: string[]) => {
                lines[0] = " Fleet board  [ close ]  /repo"
                return lines.join("\n")
            },
            expected: {
                rule: "header-defect",
                key: "panel",
                message: "panel header is missing controls or context",
            },
        },
        {
            name: "a missing close control in the header",
            mutate: (lines: string[]) => {
                lines[0] = " Fleet board  [ view: panel ]  /repo"
                return lines.join("\n")
            },
            expected: {
                rule: "header-defect",
                key: "panel",
                message: "panel header is missing controls or context",
            },
        },
        {
            name: "a missing footer hint line",
            mutate: (lines: string[]) => {
                lines.splice(7, 2)
                return lines.join("\n")
            },
            expected: {
                rule: "footer-defect",
                key: "panel",
                message: "panel footer hints are missing or clipped",
            },
        },
        {
            name: "a missing footer close control",
            mutate: (lines: string[]) => {
                lines.splice(8, 1)
                return lines.join("\n")
            },
            expected: {
                rule: "footer-defect",
                key: "panel",
                message: "panel footer close control is missing or clipped",
            },
        },
        {
            name: "an extra arrow in the lane header",
            mutate: (lines: string[]) => {
                lines[2] = lines[2].replace("Last changed 1", "Last changed 1 Desc ↓")
                return lines.join("\n")
            },
            expected: {
                rule: "clipped-column",
                key: "lane@2",
                message: "column header is clipped or incomplete",
            },
        },
        {
            name: "an incomplete lane header",
            mutate: (lines: string[]) => {
                lines[2] = lines[2].replace("Last changed 1", "changed")
                return lines.join("\n")
            },
            expected: {
                rule: "clipped-column",
                key: "lane@2",
                message: "column header is clipped or incomplete",
            },
        },
        {
            name: "a clipped lane header padding",
            mutate: (lines: string[]) => {
                const chars = [...lines[2]]
                chars[37] = "x"
                lines[2] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "clipped-column",
                key: "lane@2",
                message: "column header padding is clipped",
            },
        },
        {
            name: "lane columns that are not whole-lane spaced",
            mutate: (lines: string[]) => {
                lines[2] = ` ${laneHeader("Backlog", 3)}  ${laneHeader("Ready", 1)}`.padEnd(80)
                return lines.join("\n")
            },
            expected: {
                rule: "clipped-column",
                key: "lane@2",
                message: "lane columns do not preserve whole-lane width",
            },
        },
        {
            name: "card content outside the whole-lane bounds",
            mutate: (lines: string[]) => {
                const chars = [...lines[3]]
                chars[38] = "x"
                lines[3] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "card-spill",
                key: "row-3",
                message: "content spills outside the whole-lane bounds",
            },
        },
        {
            name: "card content in the lane padding",
            mutate: (lines: string[]) => {
                const chars = [...lines[3]]
                chars[1] = "x"
                lines[3] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "card-spill",
                key: "row-3",
                message: "card content spills into the lane padding",
            },
        },
        {
            name: "a missing selected-card gutter",
            mutate: (lines: string[]) => {
                lines[3] = lines[3].replace("▌ ", "  ")
                return lines.join("\n")
            },
            expected: {
                rule: "selection-defect",
                key: "panel",
                message: "populated panel frame has no selected-card gutter",
            },
        },
        {
            name: "duplicate selected-card gutters",
            mutate: (lines: string[]) => {
                const chars = [...lines[3]]
                chars[40] = "▌"
                lines[3] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "selection-defect",
                key: "row-3",
                message: "multiple selected-card gutters are visible",
            },
        },
        {
            name: "a misaligned selection gutter",
            mutate: (lines: string[]) => {
                const chars = [...lines[4]]
                chars[3] = "▌"
                lines[4] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "selection-defect",
                key: "row-4",
                message: "selection gutter is misaligned with a card row",
            },
        },
        {
            name: "a selected gutter on a non-card row",
            mutate: (lines: string[]) => {
                const chars = [...lines[4]]
                chars[2] = "▌"
                lines[4] = chars.join("")
                return lines.join("\n")
            },
            expected: {
                rule: "selection-defect",
                key: "row-4",
                message: "selected card gutter is misplaced",
            },
        },
    ])("reports $name", ({ mutate, expected }) => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        const frame = mutate(lines)

        // Act
        const violations = analyzeTuiLayout(frame, populatedPanelOptions)

        // Assert
        expect(violations).toContainEqual(expected)
    })

    it("resolves the ./tui package export to the active fixture entry", async () => {
        // Arrange
        const pluginRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..")
        const metadata = JSON.parse(await readFile(join(pluginRoot, "package.json"), "utf8")) as {
            exports: Record<string, string>
        }
        const fixture = await readFile(join(pluginRoot, "test/e2e/fixtures/tui-host.tsx"), "utf8")

        // Act
        const exportPath = resolve(pluginRoot, metadata.exports["./tui"])

        // Assert
        expect(exportPath).toBe(join(pluginRoot, "src/tui.tsx"))
        expect((await stat(exportPath)).isFile()).toBe(true)
        expect(fixture).toContain('import plugin from "../../../src/tui.tsx"')
    })

    it("accepts a lane clipped on the left edge by horizontal scrolling", () => {
        // Arrange
        const frame = clippedLeftPanelFrame()

        // Act
        const violations = analyzeTuiLayout(frame, populatedPanelOptions)

        // Assert
        expect(violations).toEqual([])
    })

    it("accepts a lane clipped on the right edge by horizontal scrolling", () => {
        // Arrange
        const frame = clippedRightPanelFrame()

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 102, rows: 12, viewMode: "panel", expectCards: true })

        // Assert
        expect(violations).toEqual([])
    })

    it("accepts detail footer hints and skips scrollbar rows and right-edge scrollbar glyphs", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        lines[7] = " esc / backspace / b back · ↑↓ scroll"
        const meta = [...lines[4]]
        meta[78] = "▌"
        lines[4] = meta.join("")
        const card = [...lines[3]]
        card[78] = "█"
        lines[3] = card.join("")
        lines.splice(6, 0, ` ${"█".repeat(19)}▌`, "                                  ▀")
        const frame = lines.join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, populatedPanelOptions)

        // Assert
        expect(violations).toEqual([])
    })

    it("reports a panel frame with no complete column lanes", () => {
        // Arrange
        const frame = ["plain terminal output", ""].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, panelLayoutOptions)

        // Assert
        expect(violations).toContainEqual({
            rule: "missing-lane",
            key: "panel",
            message: "panel frame has no complete column lanes",
        })
    })

    it("reports a populated panel with no flat card rows", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        lines[3] = panelRow([laneFill(""), laneFill("")])
        lines[4] = panelRow([laneFill(""), laneFill("")])
        lines.splice(5, 1)
        const frame = lines.join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, populatedPanelOptions)

        // Assert
        expect(violations).toContainEqual({
            rule: "missing-card",
            key: "panel",
            message: "populated panel frame has no flat card rows",
        })
    })

    it("ignores lane-title substrings that are not standalone lane headers", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        lines[2] = " Backlogx Desc ↓ Last changed 3 Ready. Desc ↓ Last changed 1 xBacklog ".padEnd(80)
        const frame = lines.join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, populatedPanelOptions)

        // Assert
        expect(violations).toEqual([
            {
                rule: "missing-lane",
                key: "panel",
                message: "panel frame has no complete column lanes",
            },
        ])
    })

    it("detects text overlapping box borders across multiple box shapes", () => {
        // Arrange
        const frame = ["└┘", "└ without close", "└──┘", "┌─text─┐", "┌──┐ ┌─text─┐", "┌──┐ ┌──┐"].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 40, rows: 10, viewMode: "panel" })

        // Assert
        expect(violations).toContainEqual({
            rule: "border-overlap",
            key: "row-3",
            message: "text overlaps a box border",
        })
        expect(violations).toContainEqual({
            rule: "border-overlap",
            key: "row-4",
            message: "text overlaps a box border",
        })
        expect(violations.some((violation) => violation.key === "row-0")).toBe(false)
        expect(violations.some((violation) => violation.key === "row-1")).toBe(false)
        expect(violations.some((violation) => violation.key === "row-5")).toBe(false)
    })

    it("reports popup border overlap, side border overlap, and outside content", () => {
        // Arrange
        const pad = "   "
        const width = 50
        const top = `${pad}┌${"─".repeat(width - 2)}┐`
        const bottomBetween = ("─click─also─works" + "─".repeat(width - 2)).slice(0, width - 2)
        const bottomText = `${pad}└${bottomBetween}┘`
        const sideBroken = `${pad}x${" ".repeat(width - 2)}│`
        const extraOutside = `${pad}│${" ".repeat(width - 2)}│EXTRA`
        const outside = `${pad}stray footer`
        const frame = [
            `${" ".repeat(30)}[ host panel: fullscreen ]`,
            outside,
            top,
            sideBroken,
            extraOutside,
            bottomText,
            outside,
        ].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 60, rows: 10, viewMode: "popup" })

        // Assert
        expect(violations).toContainEqual({
            rule: "border-overlap",
            key: "popup@2",
            message: "popup footer overlaps the bottom border",
        })
        expect(violations).toContainEqual({
            rule: "border-overlap",
            key: "popup@2",
            message: "popup content overlaps a side border",
        })
        expect(violations).toContainEqual({
            rule: "popup-overflow",
            key: "row-1",
            message: "content is rendered outside the popup bounds",
        })
        expect(violations).toContainEqual({
            rule: "popup-overflow",
            key: "row-4",
            message: "content is rendered outside the popup bounds",
        })
        expect(violations).toContainEqual({
            rule: "popup-overflow",
            key: "row-6",
            message: "content is rendered outside the popup bounds",
        })
        expect(violations.some((violation) => violation.key === "row-0")).toBe(false)
    })

    it("accepts a host route marker beside the host panel overlay", () => {
        // Arrange
        const pad = "   "
        const width = 50
        const frame = [
            `${" ".repeat(30)}[ host panel: fullscreen ] [ host route: home ]`,
            `${pad}┌${"─".repeat(width - 2)}┐`,
            `${pad}│${" ".repeat(width - 2)}│`,
            `${pad}└${"─".repeat(width - 2)}┘`,
        ].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 80, rows: 10, viewMode: "popup" })

        // Assert
        expect(violations).toEqual([])
    })

    it.each([
        {
            name: "no popup box",
            frame: ["plain terminal output", ""].join("\n"),
            expected: {
                rule: "popup-overflow",
                key: "popup",
                message: "popup border is missing",
            },
        },
        {
            name: "a missing popup bottom border",
            frame: [
                `${" ".repeat(30)}[ host panel: fullscreen ]`,
                `   ┌${"─".repeat(48)}┐`,
                `   │${" ".repeat(48)}│`,
            ].join("\n"),
            expected: {
                rule: "popup-overflow",
                key: "popup@1",
                message: "popup bottom border is missing or overlapped",
            },
        },
        {
            name: "a missing popup border",
            frame: [
                `${" ".repeat(30)}[ host panel: fullscreen ]`,
                `   ┌${"─".repeat(48)}┐`,
                `   │${" ".repeat(48)}│`,
            ].join("\n"),
            expected: {
                rule: "popup-overflow",
                key: "popup",
                message: "popup border is missing",
            },
        },
        {
            name: "a narrow box that is not a popup",
            frame: ["┌────┐", "│    │", "└────┘"].join("\n"),
            expected: {
                rule: "popup-overflow",
                key: "popup",
                message: "popup border is missing",
            },
        },
    ])("reports $name", ({ frame, expected }) => {
        // Arrange
        const input = { frame, options: popupLayoutOptions }

        // Act
        const violations = analyzeTuiLayout(input.frame, input.options)

        // Assert
        expect(violations).toContainEqual(expected)
    })
})

describe("visual artifacts and baselines", () => {
    it("normalizes terminal frames", () => {
        // Arrange
        const frame = 'a & b <c> "d"   \nsecond line\n\n\n'

        // Act
        const normalized = normalizeTuiFrame(frame)

        // Assert
        expect(normalized).toBe('a & b <c> "d"\nsecond line')
    })

    it("renders terminal frames as escaped SVG screenshots with fixed-cell monospace text", () => {
        // Arrange
        const frame = 'a & b <c> "d"   \n\nsecond line\n\n\n'

        // Act
        const svg = renderTerminalFrameSvg(frame, { cols: 20, rows: 4 })

        // Assert
        expect(svg).toBe(
            [
                '<svg xmlns="http://www.w3.org/2000/svg" width="192" height="96" viewBox="0 0 192 96">',
                '<rect width="192" height="96" fill="#0b0f14"/>',
                `<g fill="#d7dde5" font-family="Menlo, 'DejaVu Sans Mono', monospace" font-size="14">`,
                '<text x="12.0 20.4 28.8 37.2 45.6 54.0 62.4 70.8 79.2 87.6 96.0 104.4 112.8" y="26" xml:space="preserve">a &amp; b &lt;c&gt; &quot;d&quot;</text>',
                '<text x="12.0" y="44" xml:space="preserve"></text>',
                '<text x="12.0 20.4 28.8 37.2 45.6 54.0 62.4 70.8 79.2 87.6 96.0" y="62" xml:space="preserve">second line</text>',
                "</g>",
                "</svg>",
                "",
            ].join("\n"),
        )
    })

    it.each([
        {
            name: "panel geometry",
            scenario: "side",
            geometryUnderTest: geometry(cleanBoardGeometry()),
            expected: {
                scenario: "side",
                viewportWidth: 1000,
                panelWidth: 623,
                columns: [
                    { id: "backlog", width: 230, cardIds: ["T-0101"] },
                    { id: "ready", width: 230, cardIds: [] },
                ],
                keys: [
                    "fleet-card-T-0101",
                    "fleet-card-title-T-0101",
                    "fleet-column-backlog",
                    "fleet-column-cards-backlog",
                    "fleet-column-cards-ready",
                    "fleet-column-count-backlog",
                    "fleet-column-count-ready",
                    "fleet-column-header-backlog",
                    "fleet-column-header-ready",
                    "fleet-column-ready",
                    "fleet-column-title-backlog",
                    "fleet-column-title-ready",
                    "fleet-columns",
                    "fleet-panel",
                    "fleet-sort-backlog",
                    "fleet-title",
                    "host-panel",
                ],
            },
        },
        {
            name: "dialog geometry",
            scenario: "popup",
            geometryUnderTest: geometry([
                element("host-dialog-board", "div", box(0, 0, 623, 600)),
                element("fleet-column-backlog", "col", box(20, 20, 280.4, 300), "host-dialog-board"),
                element("fleet-card-T-0101", "col", box(30, 100, 260, 90), "fleet-column-backlog"),
            ]),
            expected: {
                scenario: "popup",
                viewportWidth: 1000,
                panelWidth: 623,
                columns: [{ id: "backlog", width: 280, cardIds: ["T-0101"] }],
                keys: ["fleet-card-T-0101", "fleet-column-backlog", "host-dialog-board"],
            },
        },
        {
            name: "task dialog geometry",
            scenario: "task-detail",
            geometryUnderTest: geometry([
                element("host-dialog-task", "div", box(0, 0, 1000, 800)),
                element("host-dialog-task-frame", "div", box(90, 100, 820, 500)),
                element("fleet-detail", "col", box(106, 116, 788, 300), "host-dialog-task-frame"),
            ]),
            expected: {
                scenario: "task-detail",
                viewportWidth: 1000,
                panelWidth: 820,
                columns: [],
                keys: ["fleet-detail", "host-dialog-task", "host-dialog-task-frame"],
            },
        },
        {
            name: "detached geometry",
            scenario: "detached",
            geometryUnderTest: geometry([element("fleet-title", "text", box(0, 0, 10, 10))]),
            expected: {
                scenario: "detached",
                viewportWidth: 1000,
                panelWidth: 0,
                columns: [],
                keys: ["fleet-title"],
            },
        },
    ])("extracts a GUI baseline from $name", ({ scenario, geometryUnderTest, expected }) => {
        // Arrange
        const input = { scenario, geometry: geometryUnderTest }

        // Act
        const baseline = guiLayoutBaseline(input.scenario, input.geometry)

        // Assert
        expect(baseline).toEqual(expected)
    })

    const baseGuiBaseline: GuiLayoutBaseline = {
        scenario: "side",
        viewportWidth: 1000,
        panelWidth: 623,
        columns: [
            { id: "backlog", width: 280, cardIds: ["T-0102", "T-0101"] },
            { id: "ready", width: 280, cardIds: [] },
        ],
        keys: ["fleet-column-backlog", "fleet-title"],
    }
    const tolerantGuiBaseline: GuiLayoutBaseline = {
        ...baseGuiBaseline,
        viewportWidth: 1001,
        panelWidth: 624,
        columns: [
            { id: "backlog", width: 281, cardIds: ["T-0102", "T-0101"] },
            { id: "ready", width: 279, cardIds: [] },
        ],
    }
    const differentGuiBaseline: GuiLayoutBaseline = {
        scenario: "popup",
        viewportWidth: 900,
        panelWidth: 500,
        columns: [
            { id: "ready", width: 200, cardIds: ["T-0201"] },
            { id: "doing", width: 200, cardIds: [] },
            { id: "done", width: 200, cardIds: [] },
        ],
        keys: ["fleet-column-ready"],
    }

    it.each([
        {
            name: "identical baselines",
            actual: baseGuiBaseline,
            expectedDifferences: [],
        },
        {
            name: "baselines within one pixel of tolerance",
            actual: tolerantGuiBaseline,
            expectedDifferences: [],
        },
        {
            name: "baselines differing in every structural field",
            actual: differentGuiBaseline,
            expectedDifferences: [
                "scenario differs: expected side, got popup",
                "viewport width differs: expected 1000, got 900",
                "panel width differs: expected 623, got 500",
                "column count differs: expected 2, got 3",
                "column 0 id differs: expected backlog, got ready",
                "column backlog width differs: expected 280, got 200",
                "column backlog cards differ: expected [T-0102, T-0101], got [T-0201]",
                "column 1 id differs: expected ready, got doing",
                "column ready width differs: expected 280, got 200",
                "rendered element keys differ: missing [fleet-column-backlog, fleet-title], unexpected [fleet-column-ready]",
            ],
        },
        {
            name: "baselines with the same key count but a changed key",
            actual: { ...baseGuiBaseline, keys: ["fleet-column-backlog", "fleet-other"] },
            expectedDifferences: ["rendered element keys differ: missing [fleet-title], unexpected [fleet-other]"],
        },
        {
            name: "baselines with a shorter key list",
            actual: { ...baseGuiBaseline, keys: ["fleet-column-backlog"] },
            expectedDifferences: ["rendered element keys differ: missing [fleet-title], unexpected []"],
        },
        {
            name: "baselines with an extra key",
            actual: { ...baseGuiBaseline, keys: ["fleet-column-backlog", "fleet-extra", "fleet-title"] },
            expectedDifferences: ["rendered element keys differ: missing [], unexpected [fleet-extra]"],
        },
    ])("compares GUI baselines: $name", ({ actual, expectedDifferences }) => {
        // Arrange
        const input = { expected: baseGuiBaseline, actual, tolerance: 1 }

        // Act
        const differences = diffGuiBaseline(input.expected, input.actual, input.tolerance)

        // Assert
        expect(differences).toEqual(expectedDifferences)
    })

    it.each([
        {
            name: "equal baselines after normalization",
            expected: "line one\nline two",
            actual: "line one   \nline two\n",
            differences: [],
        },
        {
            name: "a shorter actual frame",
            expected: "line one\nline two",
            actual: "line one",
            differences: ['line 2: expected "line two", got ""'],
        },
        {
            name: "a longer actual frame",
            expected: "line one",
            actual: "line one\nline two\nline three",
            differences: ['line 2: expected "", got "line two"', 'line 3: expected "", got "line three"'],
        },
        {
            name: "a changed line",
            expected: "line one\nline two",
            actual: "line one\nline changed",
            differences: ['line 2: expected "line two", got "line changed"'],
        },
    ])("compares TUI baselines: $name", ({ expected, actual, differences }) => {
        // Arrange
        const input = { expected, actual }

        // Act
        const diff = diffTuiBaseline(input.expected, input.actual)

        // Assert
        expect(diff).toEqual(differences)
    })
})

describe("board fixture states", () => {
    it("serves an empty board task list", () => {
        // Arrange
        const port = createBoardDataPort({ state: "empty" })

        // Act
        const tasks = port.call("list")

        // Assert
        expect(tasks).toEqual([])
    })

    it("serves empty board status counts", () => {
        // Arrange
        const port = createBoardDataPort({ state: "empty" })

        // Act
        const status = port.call("status")

        // Assert
        expect(status).toMatchObject({ counts: { backlog: 0, ready: 0 }, ready: [], blocked: [] })
    })

    it("serves empty board stats", () => {
        // Arrange
        const port = createBoardDataPort({ state: "empty" })

        // Act
        const stats = port.call("stats")

        // Assert
        expect(stats).toMatchObject({ total: 0, counts: {}, blocked_reasons: {} })
    })

    it("serves no board task for an empty show request", () => {
        // Arrange
        const port = createBoardDataPort({ state: "empty" })

        // Act
        const shown = port.call("show", { id: "T-0101" })

        // Assert
        expect(shown).toBeUndefined()
    })

    it("serves all seven tasks for a blocked board fixture", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const tasks = port.call("list") as unknown[]

        // Assert
        expect(tasks).toHaveLength(7)
    })

    it("serves the blocked task with its reason in the fixture list", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const tasks = port.call("list")

        // Assert
        expect(tasks).toEqual(
            expect.arrayContaining([
                expect.objectContaining({
                    id: "T-0301",
                    status: "blocked",
                    blocked_reason: "Waiting on review approval",
                }),
            ]),
        )
    })

    it("serves blocked board status details", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const status = port.call("status")

        // Assert
        expect(status).toMatchObject({ counts: { blocked: 1 }, blocked: [{ id: "T-0301" }] })
    })

    it("serves blocked board stats", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const stats = port.call("stats")

        // Assert
        expect(stats).toMatchObject({
            total: 7,
            blocked_reasons: { "Waiting on review approval": 1 },
        })
    })

    it("serves the blocked task detail for a show request", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const shown = port.call("show", { id: "T-0301" })

        // Assert
        expect(shown).toMatchObject({ id: "T-0301", blocked_reason: "Waiting on review approval" })
    })

    it("adds tags to the tag overflow fixture without changing the populated tasks", () => {
        // Arrange
        const populated = createBoardDataPort({ state: "populated" })
        const tagged = createBoardDataPort({ state: "tag-overflow" })

        // Act
        const plain = populated.call("list") as Array<{ id: string; tags?: string[] }>
        const withTags = tagged.call("list") as Array<{ id: string; tags?: string[] }>

        // Assert
        expect(withTags.map(({ tags: _tags, ...rest }) => rest)).toEqual(plain.map(({ tags: _tags, ...rest }) => rest))
        expect(plain.map((task) => task.tags)).toEqual(plain.map(() => []))
        expect(withTags.find((task) => task.id === "T-0101")?.tags).toEqual(["ui", "core"])
    })

    it("gives the tag overflow fixture one overflowing card and one untagged card", () => {
        // Arrange
        const port = createBoardDataPort({ state: "tag-overflow" })

        // Act
        const tasks = port.call("list") as Array<{ id: string; tags?: string[] }>

        // Assert
        expect(tasks.find((task) => task.id === "T-0103")?.tags?.length).toBeGreaterThanOrEqual(6)
        expect(tasks.find((task) => task.id === "T-0202")?.tags).toEqual([])
    })

    it("serves all card design-token fixture variants", () => {
        // Arrange
        const port = createBoardDataPort({ state: "tokens" })

        // Act
        const tasks = port.call("list") as Array<{
            id: string
            size: string
            risk: string
            priority: number
        }>

        // Assert
        expect(tasks.map((task) => [task.id, task.size, task.risk, task.priority])).toEqual([
            ["T-0401", "XS", "trivial", 5],
            ["T-0402", "S", "standard", 10],
            ["T-0403", "M", "risky", 40],
            ["T-0404", "L", "unclassified", 100],
        ])
    })

    it("serves glossary rows with active terms, aliases, and an archived term", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const glossary = port.call("glossary") as {
            terms: Array<{ term: string; definition: string; aliases?: string[]; status?: string }>
        }

        // Assert
        expect(glossary.terms.map((entry) => entry.term)).toEqual([
            "workspace",
            "agent",
            "board",
            "change request",
            "legacy term",
        ])
        expect(glossary.terms).toEqual(
            expect.arrayContaining([
                expect.objectContaining({
                    term: "agent",
                    definition: "Prompt file that implements a role.",
                    aliases: ["assistant"],
                }),
                expect.objectContaining({
                    term: "workspace",
                    aliases: ["project folder", "shared root directory"],
                }),
                expect.objectContaining({ term: "legacy term", status: "archived" }),
            ]),
        )
    })

    it("serves and journals glossary rows through the workflow fixture port", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const glossary = port.call("glossary") as { terms: Array<{ term: string }> }

        // Assert
        expect(glossary.terms.map((entry) => entry.term)).toContain("board")
        expect(glossary.terms.map((entry) => entry.term)).toContain("legacy term")
        expect(port.snapshot().calls).toContainEqual({ method: "glossary" })
    })
})

describe("card design tokens", () => {
    const token: DesignTokenValue = {
        text: "S",
        color: "rgb(154, 160, 166)",
        fontSize: "10px",
        borderTopWidth: "1px",
        borderTopStyle: "solid",
        borderTopColor: "rgb(68, 68, 68)",
        borderRadius: "3px",
        padding: "2px",
    }

    it("accepts a token snapshot identical to the reviewed design", () => {
        // Arrange
        const expected: DesignTokenBaseline = { "size-badge": token }
        const actual: DesignTokenBaseline = { "size-badge": token }

        // Act
        const differences = diffDesignTokens(expected, actual)

        // Assert
        expect(differences).toEqual([])
    })

    it("reports a changed token field", () => {
        // Arrange
        const expected: DesignTokenBaseline = { "size-badge": token }
        const actual: DesignTokenBaseline = {
            "size-badge": { ...token, fontSize: "11px" },
        }

        // Act
        const differences = diffDesignTokens(expected, actual)

        // Assert
        expect(differences).toEqual(['size-badge.fontSize: expected "10px", got "11px"'])
    })

    it("reports missing and unexpected token probes", () => {
        // Arrange
        const expected: DesignTokenBaseline = { missing: token, present: token }
        const actual: DesignTokenBaseline = { present: token, unexpected: token }

        // Act
        const differences = diffDesignTokens(expected, actual)

        // Assert
        expect(differences).toEqual([
            "missing design token probe: missing",
            "unexpected design token probe: unexpected",
        ])
    })

    it("builds the browser probe from the reviewed token selector list", () => {
        // Arrange
        const expression = GUI_DESIGN_TOKEN_EXPRESSION

        // Act
        const includesProbe = expression.includes("fleet-card-badge-size-T-0402")

        // Assert
        expect(includesProbe).toBe(true)
    })
})

describe("visual baseline review manifest", () => {
    it("trims a valid baseline review note", () => {
        // Arrange
        const input = "  Reviewed layout and token updates  "

        // Act
        const normalized = normalizeBaselineReviewNote(input)

        // Assert
        expect(normalized).toBe("Reviewed layout and token updates")
    })

    it.each([
        { name: "missing", input: undefined },
        { name: "too short", input: "too short" },
    ])("rejects a $name baseline review note", ({ input }) => {
        // Arrange
        const note = input

        // Act
        const normalize = () => normalizeBaselineReviewNote(note)

        // Assert
        expect(normalize).toThrow("visual baseline updates require a review note of at least 12 characters")
    })

    it("collects hashes for every baseline file except the review manifest", async () => {
        // Arrange
        const root = await mkdtemp(join(tmpdir(), "oc-fleet-visual-review-"))
        const jsonPath = join(root, "gui", "scenario.json")
        const imagePath = join(root, "screenshots", "gui", "scenario.png")
        const manifestPath = join(root, "review.json")
        await mkdir(join(root, "gui"), { recursive: true })
        await mkdir(join(root, "screenshots", "gui"), { recursive: true })
        const jsonText = '{"scenario":"side"}\n'
        const imageBytes = Buffer.from([1, 2, 3])
        await writeFile(jsonPath, jsonText)
        await writeFile(imagePath, imageBytes)
        await writeFile(manifestPath, '{"version":1}\n')
        await symlink(jsonPath, join(root, "linked.json"))

        try {
            // Act
            const entries = await collectBaselineEntries(root)

            // Assert
            expect(entries).toEqual([
                { path: "gui/scenario.json", sha256: hashBaselineBytes(jsonText) },
                { path: "screenshots/gui/scenario.png", sha256: hashBaselineBytes(imageBytes) },
            ])
        } finally {
            await rm(root, { recursive: true, force: true })
        }
    })

    it("creates a sorted manifest with reviewed metadata and note", () => {
        // Arrange
        const entries: BaselineReviewEntry[] = [
            { path: "tui/scenario.txt", sha256: "bbb" },
            { path: "gui/scenario.json", sha256: "aaa" },
        ]

        // Act
        const manifest = createReviewManifest(entries, "  Reviewed layout updates  ")

        // Assert
        expect(manifest).toEqual({
            version: 1,
            reviewed: true,
            note: "Reviewed layout updates",
            entries: [
                { path: "gui/scenario.json", sha256: "aaa" },
                { path: "tui/scenario.txt", sha256: "bbb" },
            ],
        })
    })

    it("accepts a manifest that matches all baseline hashes and its review note", () => {
        // Arrange
        const entries: BaselineReviewEntry[] = [
            { path: "gui/scenario.json", sha256: "aaa" },
            { path: "tui/scenario.txt", sha256: "bbb" },
        ]
        const manifest: BaselineReviewManifest = {
            version: 1,
            reviewed: true,
            note: "Reviewed complete baseline set",
            entries: [...entries].reverse(),
        }

        // Act
        const differences = diffReviewManifest(manifest, entries)

        // Assert
        expect(differences).toEqual([])
    })

    it("reports malformed, missing, changed, and unexpected baseline entries", () => {
        // Arrange
        const manifest: BaselineReviewManifest = {
            version: 2,
            reviewed: false,
            note: "short",
            entries: [
                { path: "gui/missing.json", sha256: "missing-hash" },
                { path: "gui/changed.json", sha256: "old" },
            ],
        }
        const actual: BaselineReviewEntry[] = [
            { path: "tui/unexpected.txt", sha256: "extra" },
            { path: "gui/changed.json", sha256: "new" },
        ]

        // Act
        const differences = diffReviewManifest(manifest, actual)

        // Assert
        expect(differences).toEqual([
            "review manifest version differs: expected 1, got 2",
            "review manifest is not marked reviewed",
            "review manifest note is shorter than 12 characters",
            "baseline hash mismatch for gui/changed.json: expected old, got new",
            "missing reviewed baseline file: gui/missing.json",
            "unreviewed baseline file: tui/unexpected.txt",
        ])
    })
})
