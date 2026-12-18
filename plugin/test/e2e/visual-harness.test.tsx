// State-based unit tests and contract tests for the visual layout analyzers,
// baseline comparison, SVG rendering, and deterministic board fixture states.
// The true external-boundary visual checks live in visual-regression.test.tsx.

import { describe, expect, it } from "vitest"
import { createBoardDataPort } from "./harness/board-data.ts"
import {
    analyzeGuiLayout,
    analyzeTuiLayout,
    GUI_GEOMETRY_EXPRESSION,
    normalizeTuiFrame,
    renderTerminalFrameSvg,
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
        element("fleet-columns", "row", box(21, 60, 581, 500), "fleet-panel"),
        element("fleet-column-backlog", "col", box(21, 60, 280, 300), "fleet-columns"),
        element("fleet-column-header-backlog", "row", box(30, 69, 262, 24), "fleet-column-backlog"),
        element("fleet-column-title-backlog", "text", box(30, 69, 60, 20), "fleet-column-header-backlog", {
            text: "Backlog",
        }),
        element("fleet-sort-backlog", "button", box(150, 69, 60, 24), "fleet-column-header-backlog", {
            text: "Changed",
        }),
        element("fleet-column-count-backlog", "text", box(220, 69, 12, 20), "fleet-column-header-backlog", {
            text: "3",
        }),
        element("fleet-card-T-0101", "col", box(30, 100, 262, 90), "fleet-column-backlog"),
        element("fleet-card-title-T-0101", "text", box(37, 107, 120, 20), "fleet-card-T-0101", {
            text: "Backlog alpha",
        }),
        element("fleet-column-ready", "col", box(309, 60, 280, 300), "fleet-columns"),
        element("fleet-column-header-ready", "row", box(318, 69, 262, 24), "fleet-column-ready"),
        element("fleet-column-title-ready", "text", box(318, 69, 40, 20), "fleet-column-header-ready", {
            text: "Ready",
        }),
        element("fleet-column-count-ready", "text", box(560, 69, 12, 20), "fleet-column-header-ready", {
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

function laneTop(): string {
    return `┌${"─".repeat(32)}┐`
}

function laneBottom(): string {
    return `└${"─".repeat(32)}┘`
}

function laneHeader(text = "Backlog            ↓ Changed 3"): string {
    return `│ ${text.padEnd(30, " ").slice(0, 30)} │`
}

function cardTop(): string {
    return `│┌${"─".repeat(30)}┐│`
}

function cardBottom(): string {
    return `│└${"─".repeat(30)}┘│`
}

function cardRow(text: string): string {
    return `││ ${text.padEnd(28, " ").slice(0, 28)} ││`
}

function cleanPanelFrame(): string {
    return [
        " Fleet board  [ view: panel ]  [ close ]",
        "",
        laneTop(),
        laneHeader(),
        cardTop(),
        cardRow("T-0102  Backlog beta"),
        cardRow("P30 · S/standard"),
        cardBottom(),
        laneBottom(),
        "",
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

describe("TUI layout analyzer", () => {
    it("accepts clean panel, popup, and overlay frames", () => {
        // Arrange
        const panel = cleanPanelFrame()
        const popup = cleanPopupFrame()

        // Act
        const panelViolations = analyzeTuiLayout(panel, { cols: 60, rows: 12, viewMode: "panel" })
        const popupViolations = analyzeTuiLayout(popup, { cols: 60, rows: 8, viewMode: "popup" })
        const overlayViolations = analyzeTuiLayout(panel, {
            cols: 60,
            rows: 12,
            viewMode: "panel",
            overlay: true,
        })

        // Assert
        expect(panelViolations).toEqual([])
        expect(popupViolations).toEqual([])
        expect(overlayViolations).toEqual([])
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

    it("reports broken lane borders, clipped headers, and card spills", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        lines[3] = "│Backlog            ↓ Changed 3 │"
        lines[5] = `││${"x".repeat(30)}││`
        lines[6] = "││ P30 · S/standard spills past the card border x"
        const frame = lines.join("\n")
        const cardOutside = [
            " Fleet board",
            "",
            laneTop(),
            laneHeader(),
            laneBottom(),
            "",
            cardTop(),
            cardRow("T-0102  Backlog beta"),
            cardBottom(),
        ].join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 60, rows: 12, viewMode: "panel" })
        const outsideViolations = analyzeTuiLayout(cardOutside, { cols: 60, rows: 12, viewMode: "panel" })

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-column",
            key: "lane@2",
            message: "column border is overwritten or missing",
        })
        expect(violations).toContainEqual({
            rule: "clipped-column",
            key: "lane@2",
            message: "column header padding or border is clipped",
        })
        expect(violations).toContainEqual({
            rule: "card-spill",
            key: "card@4",
            message: "card border is overwritten or missing",
        })
        expect(violations).toContainEqual({
            rule: "card-spill",
            key: "card@4",
            message: "card content touches or spills past the card border",
        })
        expect(outsideViolations).toContainEqual({
            rule: "card-spill",
            key: "card@6",
            message: "card is outside the lane bounds",
        })
    })

    it("reports incomplete lane headers without a sort indicator or count", () => {
        // Arrange
        const lines = cleanPanelFrame().split("\n")
        lines[3] = laneHeader("Backlog without sort metadata")
        const frame = lines.join("\n")

        // Act
        const violations = analyzeTuiLayout(frame, { cols: 60, rows: 12, viewMode: "panel" })

        // Assert
        expect(violations).toContainEqual({
            rule: "clipped-column",
            key: "lane@2",
            message: "column header is clipped or incomplete",
        })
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

    it("reports missing popup borders and narrow boxes that are not popups", () => {
        // Arrange
        const noBox = ["plain terminal output", ""].join("\n")
        const noBottom = [
            `${" ".repeat(30)}[ host panel: fullscreen ]`,
            `   ┌${"─".repeat(48)}┐`,
            `   │${" ".repeat(48)}│`,
        ].join("\n")
        const tooNarrow = ["┌────┐", "│    │", "└────┘"].join("\n")

        // Act
        const noBoxViolations = analyzeTuiLayout(noBox, { cols: 60, rows: 5, viewMode: "popup" })
        const noBottomViolations = analyzeTuiLayout(noBottom, { cols: 60, rows: 5, viewMode: "popup" })
        const tooNarrowViolations = analyzeTuiLayout(tooNarrow, { cols: 60, rows: 5, viewMode: "popup" })

        // Assert
        expect(noBoxViolations).toContainEqual({
            rule: "popup-overflow",
            key: "popup",
            message: "popup border is missing",
        })
        expect(noBottomViolations).toContainEqual({
            rule: "popup-overflow",
            key: "popup@1",
            message: "popup bottom border is missing or overlapped",
        })
        expect(noBottomViolations).toContainEqual({
            rule: "popup-overflow",
            key: "popup",
            message: "popup border is missing",
        })
        expect(tooNarrowViolations).toContainEqual({
            rule: "popup-overflow",
            key: "popup",
            message: "popup border is missing",
        })
    })
})

describe("visual artifacts and baselines", () => {
    it("normalizes terminal frames and renders escaped SVG screenshots", () => {
        // Arrange
        const frame = 'a & b <c> "d"   \nsecond line\n\n\n'

        // Act
        const normalized = normalizeTuiFrame(frame)
        const svg = renderTerminalFrameSvg(frame, { cols: 20, rows: 4 })

        // Assert
        expect(normalized).toBe('a & b <c> "d"\nsecond line')
        expect(svg).toContain('width="192"')
        expect(svg).toContain("a &amp; b &lt;c&gt; &quot;d&quot;")
        expect(svg).toContain("second line")
    })

    it("extracts a GUI baseline from panel or dialog geometry and element keys", () => {
        // Arrange
        const panel = geometry(cleanBoardGeometry())
        const dialogElements = [
            element("host-dialog-board", "div", box(0, 0, 623, 600)),
            element("fleet-column-backlog", "col", box(20, 20, 280.4, 300), "host-dialog-board"),
            element("fleet-card-T-0101", "col", box(30, 100, 260, 90), "fleet-column-backlog"),
        ]
        const detached = geometry([element("fleet-title", "text", box(0, 0, 10, 10))])

        // Act
        const panelBaseline = guiLayoutBaseline("side", panel)
        const dialogBaseline = guiLayoutBaseline("popup", geometry(dialogElements))
        const detachedBaseline = guiLayoutBaseline("detached", detached)

        // Assert
        expect(panelBaseline.viewportWidth).toBe(1000)
        expect(panelBaseline.panelWidth).toBe(623)
        expect(panelBaseline.columns).toEqual([
            { id: "backlog", width: 280, cardIds: ["T-0101"] },
            { id: "ready", width: 280, cardIds: [] },
        ])
        expect(panelBaseline.keys).toContain("fleet-card-T-0101")
        expect(dialogBaseline.panelWidth).toBe(623)
        expect(dialogBaseline.columns[0].width).toBe(280)
        expect(detachedBaseline.panelWidth).toBe(0)
        expect(detachedBaseline.columns).toEqual([])
    })

    it("compares GUI baselines with tolerance and reports every structural difference", () => {
        // Arrange
        const expected: GuiLayoutBaseline = {
            scenario: "side",
            viewportWidth: 1000,
            panelWidth: 623,
            columns: [
                { id: "backlog", width: 280, cardIds: ["T-0102", "T-0101"] },
                { id: "ready", width: 280, cardIds: [] },
            ],
            keys: ["fleet-column-backlog", "fleet-title"],
        }
        const tolerant: GuiLayoutBaseline = {
            ...expected,
            viewportWidth: 1001,
            panelWidth: 624,
            columns: [
                { id: "backlog", width: 281, cardIds: ["T-0102", "T-0101"] },
                { id: "ready", width: 279, cardIds: [] },
            ],
        }
        const different: GuiLayoutBaseline = {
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
        const differentKeys: GuiLayoutBaseline = {
            ...expected,
            keys: ["fleet-column-backlog", "fleet-other"],
        }
        const shorterKeys: GuiLayoutBaseline = {
            ...expected,
            keys: ["fleet-column-backlog"],
        }

        // Act
        const equalDiff = diffGuiBaseline(expected, expected, 1)
        const tolerantDiff = diffGuiBaseline(expected, tolerant, 1)
        const differentDiff = diffGuiBaseline(expected, different, 1)
        const keyDiff = diffGuiBaseline(expected, differentKeys, 1)
        const lengthDiff = diffGuiBaseline(expected, shorterKeys, 1)

        // Assert
        expect(equalDiff).toEqual([])
        expect(tolerantDiff).toEqual([])
        expect(differentDiff).toEqual([
            "scenario differs: expected side, got popup",
            "viewport width differs: expected 1000, got 900",
            "panel width differs: expected 623, got 500",
            "column count differs: expected 2, got 3",
            "column 0 id differs: expected backlog, got ready",
            "column backlog width differs: expected 280, got 200",
            "column backlog cards differ: expected [T-0102, T-0101], got [T-0201]",
            "column 1 id differs: expected ready, got doing",
            "column ready width differs: expected 280, got 200",
            "rendered element keys differ from the reviewed baseline",
        ])
        expect(keyDiff).toEqual(["rendered element keys differ from the reviewed baseline"])
        expect(lengthDiff).toEqual(["rendered element keys differ from the reviewed baseline"])
    })

    it("compares normalized TUI baselines line by line", () => {
        // Arrange
        const expected = "line one\nline two"
        const same = "line one   \nline two\n"

        // Act
        const equalDiff = diffTuiBaseline(expected, same)
        const shorterDiff = diffTuiBaseline("line one\nline two", "line one")
        const longerDiff = diffTuiBaseline("line one", "line one\nline two\nline three")
        const changedDiff = diffTuiBaseline("line one\nline two", "line one\nline changed")

        // Assert
        expect(equalDiff).toEqual([])
        expect(shorterDiff).toEqual(['line 2: expected "line two", got ""'])
        expect(longerDiff).toEqual(['line 2: expected "", got "line two"', 'line 3: expected "", got "line three"'])
        expect(changedDiff).toEqual(['line 2: expected "line two", got "line changed"'])
    })
})

describe("board fixture states", () => {
    it("serves an empty board with zero counts", () => {
        // Arrange
        const port = createBoardDataPort({ state: "empty" })

        // Act
        const tasks = port.call("list") as unknown[]
        const status = port.call("status") as { counts: Record<string, number> }
        const stats = port.call("stats") as { total: number; blocked_reasons: Record<string, number> }
        const shown = port.call("show", { id: "T-0101" })

        // Assert
        expect(tasks).toEqual([])
        expect(status.counts.backlog).toBe(0)
        expect(status.counts.ready).toBe(0)
        expect(stats.total).toBe(0)
        expect(stats.blocked_reasons).toEqual({})
        expect(shown).toBeUndefined()
    })

    it("serves a blocked task and blocked reason for blocked layouts", () => {
        // Arrange
        const port = createBoardDataPort({ state: "blocked" })

        // Act
        const tasks = port.call("list") as Array<{ id: string; blocked_reason?: string }>
        const status = port.call("status") as { counts: Record<string, number>; blocked: Array<{ id: string }> }
        const stats = port.call("stats") as { total: number; blocked_reasons: Record<string, number> }
        const shown = port.call("show", { id: "T-0301" }) as { id: string; blocked_reason?: string }

        // Assert
        expect(tasks).toHaveLength(7)
        expect(tasks.some((task) => task.id === "T-0301")).toBe(true)
        expect(status.counts.blocked).toBe(1)
        expect(status.blocked.map((task) => task.id)).toEqual(["T-0301"])
        expect(stats.total).toBe(7)
        expect(stats.blocked_reasons).toEqual({ "Waiting on review approval": 1 })
        expect(shown.blocked_reason).toBe("Waiting on review approval")
    })
})
