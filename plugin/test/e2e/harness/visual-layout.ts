import { LANES, SELECTION_GUTTER, STATUS_GLYPHS, visibleText } from "../../../src/tui-format.ts"
import { LANE_STRIDE, LANE_WIDTH } from "../../../src/tui-view.ts"

export type VisualRect = {
    x: number
    y: number
    width: number
    height: number
}

export type VisualElement = {
    key: string
    role: string
    parentKey?: string
    rect: VisualRect
    scrollWidth: number
    clientWidth: number
    scrollHeight: number
    clientHeight: number
    scrollLeft?: number
    overflowX?: string
    overflowY?: string
    flexWrap?: string
    color?: string
    text?: string
}

export type VisualGeometry = {
    viewport: { width: number; height: number }
    document: { scrollWidth: number; clientWidth: number }
    elements: VisualElement[]
}

export type VisualViolation = {
    rule: string
    key: string
    message: string
}

export const LAYOUT_TOLERANCE_PX = 1

/**
 * Browser-side geometry probe used by the real Desktop host path. It reads
 * layout boxes, scroll overflow, and ancestor keys from the rendered DOM so
 * the deterministic assertions run on the same platform-tolerant geometry a
 * human sees in the screenshot.
 */
export const GUI_GEOMETRY_EXPRESSION = `(() => {
  const elements = Array.from(document.querySelectorAll("[data-key]")).map((el) => {
    const r = el.getBoundingClientRect();
    const style = getComputedStyle(el);
    let parent = el.parentElement;
    let parentKey;
    while (parent) {
      if (parent.dataset && parent.dataset.key) { parentKey = parent.dataset.key; break; }
      parent = parent.parentElement;
    }
    return {
      key: el.dataset.key,
      role: el.dataset.role || el.tagName.toLowerCase(),
      parentKey,
      rect: { x: r.x, y: r.y, width: r.width, height: r.height },
      scrollWidth: el.scrollWidth,
      clientWidth: el.clientWidth,
      scrollHeight: el.scrollHeight,
      clientHeight: el.clientHeight,
      scrollLeft: el.scrollLeft,
      overflowX: style.overflowX,
      overflowY: style.overflowY,
      flexWrap: style.flexWrap,
      color: style.color,
      text: (el.textContent || "").trim().slice(0, 200)
    };
  });
  return {
    viewport: { width: window.innerWidth, height: window.innerHeight },
    document: {
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth
    },
    elements
  };
})()`

const COLUMN_KEY = /^fleet-column-(backlog|ready|doing|review|blocked|done|cancelled)$/
const CARD_KEY = /^fleet-card-T-\d+$/
const CHIP_KEY = /^fleet-card-badge-/
const COLUMN_ROW_KEY = "fleet-columns"
const LANE_STRIP_KEY = "fleet-lanes"
const CONTAINER_KEYS = new Set([
    "host-panel",
    "host-dialog-board",
    "host-select-dialog",
    "host-dialog-task",
    "host-dialog-task-frame",
])

function isHorizontalScroller(element: VisualElement | undefined): boolean {
    return element?.overflowX === "auto" || element?.overflowX === "scroll"
}

function isVerticalScroller(element: VisualElement | undefined): boolean {
    return element?.overflowY === "auto" || element?.overflowY === "scroll"
}

function right(rect: VisualRect): number {
    return rect.x + rect.width
}

function bottom(rect: VisualRect): number {
    return rect.y + rect.height
}

function within(inner: VisualRect, outer: VisualRect, tolerance: number): boolean {
    return (
        inner.x >= outer.x - tolerance &&
        inner.y >= outer.y - tolerance &&
        right(inner) <= right(outer) + tolerance &&
        bottom(inner) <= bottom(outer) + tolerance
    )
}

function clips(overflow: string | undefined): boolean {
    return overflow === "hidden" || overflow === "auto" || overflow === "scroll"
}

function visibleRect(elements: Map<string, VisualElement>, element: VisualElement): VisualRect {
    let rect = element.rect
    let key = element.parentKey
    while (key) {
        const parent = elements.get(key)
        if (!parent) break
        if (clips(parent.overflowX)) {
            const left = Math.max(rect.x, parent.rect.x)
            const rightEdge = Math.min(right(rect), right(parent.rect))
            rect = { ...rect, x: left, width: Math.max(0, rightEdge - left) }
        }
        if (clips(parent.overflowY)) {
            const top = Math.max(rect.y, parent.rect.y)
            const bottomEdge = Math.min(bottom(rect), bottom(parent.rect))
            rect = { ...rect, y: top, height: Math.max(0, bottomEdge - top) }
        }
        key = parent.parentKey
    }
    return rect
}

function overlaps(a: VisualRect, b: VisualRect, tolerance: number): boolean {
    const width = Math.min(right(a), right(b)) - Math.max(a.x, b.x)
    const height = Math.min(bottom(a), bottom(b)) - Math.max(a.y, b.y)
    return width > tolerance && height > tolerance
}

function verticalOverlap(a: VisualRect, b: VisualRect): number {
    return Math.min(bottom(a), bottom(b)) - Math.max(a.y, b.y)
}

function ancestorKeys(elements: Map<string, VisualElement>, element: VisualElement): string[] {
    const keys: string[] = []
    let key = element.parentKey
    while (key) {
        keys.push(key)
        key = elements.get(key)?.parentKey
    }
    return keys
}

function nearestContainer(elements: Map<string, VisualElement>, element: VisualElement): string | undefined {
    return ancestorKeys(elements, element).find((key) => CONTAINER_KEYS.has(key))
}

function insideHorizontalScroller(elements: Map<string, VisualElement>, element: VisualElement): boolean {
    return ancestorKeys(elements, element).some((key) => {
        if (key !== COLUMN_ROW_KEY && key !== LANE_STRIP_KEY) return false
        return isHorizontalScroller(elements.get(key))
    })
}

/**
 * Deterministic GUI layout assertions. Thresholds are expressed in CSS pixels
 * with a one-pixel tolerance for subpixel rounding and platform font metrics;
 * text height differences across platforms are intentionally not compared.
 */
export function analyzeGuiLayout(geometry: VisualGeometry, tolerance = LAYOUT_TOLERANCE_PX): VisualViolation[] {
    const violations: VisualViolation[] = []
    const push = (rule: string, key: string, message: string) => {
        violations.push({ rule, key, message })
    }
    const elements = new Map<string, VisualElement>()
    for (const element of geometry.elements) elements.set(element.key, element)

    if (geometry.document.scrollWidth > geometry.document.clientWidth + tolerance) {
        push(
            "horizontal-overflow",
            "document",
            `document scrollWidth ${geometry.document.scrollWidth} exceeds clientWidth ${geometry.document.clientWidth}`,
        )
    }

    const columnRow = elements.get(COLUMN_ROW_KEY)
    const rowColumns = geometry.elements.filter((element) => COLUMN_KEY.test(element.key))
    if (columnRow && rowColumns.length > 0) {
        if (!isHorizontalScroller(columnRow)) {
            push("column-layout", COLUMN_ROW_KEY, "column row must scroll horizontally")
        }
        if (isVerticalScroller(columnRow)) {
            push("column-layout", COLUMN_ROW_KEY, "column row must not scroll vertically")
        }
        if (columnRow.flexWrap === "wrap") {
            push("column-wrap", COLUMN_ROW_KEY, "column row must not wrap columns")
        }
        const firstY = rowColumns[0].rect.y
        for (let index = 0; index < rowColumns.length; index += 1) {
            const column = rowColumns[index]
            const cardsKey = `fleet-column-cards-${column.key.slice("fleet-column-".length)}`
            if (!isVerticalScroller(elements.get(cardsKey))) {
                push("column-layout", cardsKey, "column card list must scroll vertically")
            }
            if (Math.abs(column.rect.y - firstY) > tolerance) {
                push("column-wrap", column.key, "column must stay on the same row as its siblings")
            }
            if (index > 0 && column.rect.x <= rowColumns[index - 1].rect.x + tolerance) {
                push("column-layout", column.key, "columns must be ordered left to right")
            }
        }
    }

    if (columnRow && rowColumns.length > 0 && Math.abs(columnRow.scrollLeft ?? 0) <= tolerance) {
        const boxLeft = columnRow.rect.x
        const boxWidth = columnRow.clientWidth > 0 ? columnRow.clientWidth : columnRow.rect.width
        const boxRight = boxLeft + boxWidth
        for (const column of rowColumns) {
            if (column.rect.x >= boxRight - tolerance) continue
            if (column.rect.x < boxLeft - tolerance || right(column.rect) > boxRight + tolerance) {
                push(
                    "partial-lane",
                    column.key,
                    `initially visible column spans ${column.rect.x}..${right(column.rect)} outside scroller client box ${boxLeft}..${boxRight}`,
                )
                continue
            }
            for (const element of geometry.elements) {
                if (!ancestorKeys(elements, element).includes(column.key)) continue
                if (element.rect.width <= 0 || element.rect.height <= 0) continue
                if (
                    element.rect.x < column.rect.x - tolerance ||
                    right(element.rect) > right(column.rect) + tolerance
                ) {
                    push(
                        "clipped-lane-content",
                        element.key,
                        "initially visible lane content extends outside its column",
                    )
                }
                if (element.scrollWidth > element.clientWidth + tolerance) {
                    push(
                        "clipped-lane-content",
                        element.key,
                        "initially visible lane content overflows its box horizontally",
                    )
                }
            }
        }
    }

    const detail = elements.get("fleet-detail")
    if (detail) {
        const ancestors = ancestorKeys(elements, detail)
        if (!ancestors.includes("host-dialog-task") || !ancestors.includes("host-dialog-task-frame")) {
            push("task-detail-overlay", "fleet-detail", "task detail must render inside the host task dialog overlay")
        }
    }

    for (const element of geometry.elements) {
        if (element.rect.width <= 0 || element.rect.height <= 0) continue
        const scrolled = insideHorizontalScroller(elements, element)
        if (!scrolled && (element.rect.x < -tolerance || right(element.rect) > geometry.viewport.width + tolerance)) {
            push("viewport-overflow", element.key, "element extends outside the viewport horizontally")
        }
        if (CONTAINER_KEYS.has(element.key)) {
            if (element.scrollWidth > element.clientWidth + tolerance) {
                push(
                    "horizontal-overflow",
                    element.key,
                    `container scrollWidth ${element.scrollWidth} exceeds clientWidth ${element.clientWidth}`,
                )
            }
            continue
        }
        if (scrolled) continue
        const containerKey = nearestContainer(elements, element)
        if (!containerKey) continue
        const container = elements.get(containerKey)
        if (!container) continue
        if (element.rect.x < container.rect.x - tolerance || right(element.rect) > right(container.rect) + tolerance) {
            push("horizontal-overflow", element.key, `element extends outside ${containerKey}`)
        }
    }

    for (const element of geometry.elements) {
        if (!COLUMN_KEY.test(element.key)) continue
        if (element.scrollWidth > element.clientWidth + tolerance) {
            push("clipped-column", element.key, "column content overflows horizontally")
        }
        const columnId = element.key.slice("fleet-column-".length)
        const headerKey = `fleet-column-header-${columnId}`
        const header = elements.get(headerKey)
        if (!header) {
            push("clipped-column", headerKey, "column header is missing")
        } else {
            if (header.rect.x < element.rect.x - tolerance || right(header.rect) > right(element.rect) + tolerance) {
                push("clipped-column", headerKey, "column header extends outside its column")
            }
            if (header.scrollWidth > header.clientWidth + tolerance) {
                push("clipped-column", headerKey, "column header content overflows horizontally")
            }
            const headerControls = [
                `fleet-column-title-${columnId}`,
                `fleet-tag-${columnId}`,
                `fleet-sort-${columnId}`,
                `fleet-sort-flip-${columnId}`,
                `fleet-column-count-${columnId}`,
            ]
                .map((key) => elements.get(key))
                .filter((control): control is VisualElement => Boolean(control))
            const wrapped = headerControls.some((control, index) =>
                headerControls.slice(index + 1).some((other) => verticalOverlap(control.rect, other.rect) <= tolerance),
            )
            if (wrapped) {
                push("column-header-wrap", headerKey, "column header controls must share one header row")
            }
            for (const child of geometry.elements) {
                if (!ancestorKeys(elements, child).includes(headerKey)) continue
                if (!within(child.rect, header.rect, tolerance)) {
                    push("clipped-column", child.key, "column header control is clipped")
                }
                if (child.scrollWidth > child.clientWidth + tolerance) {
                    push("clipped-column", child.key, "column header control overflows horizontally")
                }
            }
        }
    }

    for (const chip of geometry.elements) {
        if (CHIP_KEY.test(chip.key) && visibleText(chip.text) === "") {
            push("empty-chip", chip.key, "chip renders as an empty bordered rectangle")
        }
    }

    for (const card of geometry.elements) {
        if (!CARD_KEY.test(card.key)) continue
        if (card.scrollWidth > card.clientWidth + tolerance || card.scrollHeight > card.clientHeight + tolerance) {
            push("card-spill", card.key, "card content spills outside the card box")
        }
        const ancestors = ancestorKeys(elements, card)
        const column = ancestors.map((key) => elements.get(key)).find((item) => item && COLUMN_KEY.test(item.key))
        if (column && (card.rect.x < column.rect.x - tolerance || right(card.rect) > right(column.rect) + tolerance)) {
            push("card-spill", card.key, "card extends outside its column")
        }
        for (const child of geometry.elements) {
            if (!ancestorKeys(elements, child).includes(card.key)) continue
            if (!within(child.rect, card.rect, tolerance)) {
                push("card-spill", child.key, "card text spills outside the card bounds")
            }
            if (child.scrollWidth > child.clientWidth + tolerance) {
                push("card-spill", child.key, "card text overflows its box horizontally")
            }
        }
    }

    const columns = geometry.elements.filter((element) => COLUMN_KEY.test(element.key))
    for (let first = 0; first < columns.length; first += 1) {
        for (let second = first + 1; second < columns.length; second += 1) {
            if (overlaps(columns[first].rect, columns[second].rect, tolerance)) {
                push("overlap", `${columns[first].key}+${columns[second].key}`, "columns overlap")
            }
        }
    }
    const cards = geometry.elements.filter((element) => CARD_KEY.test(element.key))
    for (let first = 0; first < cards.length; first += 1) {
        for (let second = first + 1; second < cards.length; second += 1) {
            if (overlaps(cards[first].rect, cards[second].rect, tolerance)) {
                push("overlap", `${cards[first].key}+${cards[second].key}`, "cards overlap")
            }
        }
    }

    for (const containerKey of CONTAINER_KEYS) {
        if (!elements.has(containerKey)) continue
        const leaves = geometry.elements.filter((element) => {
            if (element.key === containerKey) return false
            if (element.role !== "button" && element.role !== "text") return false
            if (element.rect.width <= 0 || element.rect.height <= 0) return false
            return nearestContainer(elements, element) === containerKey
        })
        for (let first = 0; first < leaves.length; first += 1) {
            for (let second = first + 1; second < leaves.length; second += 1) {
                const a = leaves[first]
                const b = leaves[second]
                if (!overlaps(visibleRect(elements, a), visibleRect(elements, b), tolerance)) continue
                const aInsideB = ancestorKeys(elements, a).includes(b.key)
                const bInsideA = ancestorKeys(elements, b).includes(a.key)
                if (aInsideB || bInsideA) continue
                push("overlap", `${a.key}+${b.key}`, "controls or text overlap")
            }
        }
    }

    return violations
}

function isFill(line: string, start: number, end: number, fill: string): boolean {
    for (let column = start; column <= end; column += 1) {
        if (line[column] !== fill) return false
    }
    return true
}

function hasBrokenBorder(line: string, open: string, close: string): boolean {
    let start = line.indexOf(open)
    while (start !== -1) {
        const end = line.indexOf(close, start + 1)
        if (end !== -1) {
            const between = line.slice(start + 1, end)
            if (between.length > 0 && /[^─]/.test(between)) return true
        }
        start = line.indexOf(open, start + 1)
    }
    return false
}

const TUI_LANE_TITLES = LANES.filter((lane) => lane.id !== "all").map((lane) => lane.title)
const TUI_GLYPHS = new Set<string>(Object.values(STATUS_GLYPHS))
const TUI_SORT_HEADER = /Asc ↑|Desc ↓|Topological sort/
const TUI_LANE_PADDING = 1

type TuiLane = {
    title: string
    start: number
    contentStart: number
    full: boolean
    headerText: string
}

function escapeRegExp(value: string): string {
    return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
}

function findLaneTitleMatches(line: string): Array<{ title: string; index: number }> {
    const matches: Array<{ title: string; index: number }> = []
    for (const title of TUI_LANE_TITLES) {
        let from = 0
        for (;;) {
            const index = line.indexOf(title, from)
            if (index === -1) break
            const before = index === 0 ? " " : line[index - 1]
            if (before === " " && line[index + title.length] === " ") matches.push({ title, index })
            from = index + 1
        }
    }
    return matches.sort((left, right) => left.index - right.index)
}

function parseTuiLanes(line: string, cols: number): TuiLane[] {
    return findLaneTitleMatches(line).map((match) => {
        const start = match.index - TUI_LANE_PADDING
        const contentStart = match.index
        const contentEnd = contentStart + LANE_WIDTH - 2 * TUI_LANE_PADDING
        const headerText = line.slice(contentStart, contentEnd).trim()
        return {
            title: match.title,
            start,
            contentStart,
            full: start >= 0 && start + LANE_WIDTH <= cols,
            headerText,
        }
    })
}

function isScrollbarRow(line: string): boolean {
    return /^\s*[█▌▐▀▄]+\s*$/.test(line)
}

function isCardTitleRow(slice: string): boolean {
    const glyph = slice[2]
    const idFirst = slice[4]
    const hasGlyph =
        glyph !== undefined && TUI_GLYPHS.has(glyph) && slice[3] === " " && idFirst !== undefined && idFirst !== " "
    const selected = slice[0] === SELECTION_GUTTER && slice[1] === " "
    const unselected = slice[0] === " " && slice[1] === " "
    return (selected || unselected) && hasGlyph
}

function analyzePanelFrame(
    rawLines: readonly string[],
    violations: VisualViolation[],
    expectCards: boolean,
    cols: number,
): void {
    const push = (rule: string, key: string, message: string) => {
        violations.push({ rule, key, message })
    }
    const lines = rawLines.map((line) => line.padEnd(cols, " ").slice(0, cols))
    const headerRow = lines.findIndex((line) => line.includes("Fleet board"))
    if (headerRow === -1) {
        push("header-defect", "panel", "panel header is missing")
    } else {
        const header = lines[headerRow]
        if (!header.includes("[ view: panel ]") || !header.includes("[ close ]")) {
            push("header-defect", "panel", "panel header is missing controls or context")
        }
    }
    const laneHeaderRow = lines.findIndex(
        (line, row) => row > headerRow && TUI_SORT_HEADER.test(line) && findLaneTitleMatches(line).length > 0,
    )
    if (laneHeaderRow === -1) {
        push("missing-lane", "panel", "panel frame has no complete column lanes")
        return
    }
    const laneHeader = lines[laneHeaderRow]
    const lanes = parseTuiLanes(laneHeader, cols)
    const arrowCount = [...laneHeader.matchAll(/Asc ↑|Desc ↓/g)].length
    if (arrowCount > lanes.length) {
        push("clipped-column", `lane@${laneHeaderRow}`, "column header is clipped or incomplete")
    }
    for (let index = 0; index < lanes.length; index += 1) {
        const lane = lanes[index]
        const key = `lane@${laneHeaderRow}`
        const headerPattern = new RegExp(
            `^${escapeRegExp(lane.title)}\\s+(?:(?:Asc ↑|Desc ↓)\\s+.+|Topological sort)\\s+\\d+$`,
        )
        if (lane.full) {
            if (!headerPattern.test(lane.headerText)) {
                push("clipped-column", key, "column header is clipped or incomplete")
            }
            const slice = laneHeader.slice(lane.start, lane.start + LANE_WIDTH)
            if (slice[LANE_WIDTH - 1] !== " ") {
                push("clipped-column", key, "column header padding is clipped")
            }
        }
        if (index > 0) {
            const previous = lanes[index - 1]
            if (lane.start - previous.start !== LANE_STRIDE) {
                push("clipped-column", key, "lane columns do not preserve whole-lane width")
            }
        }
    }
    const footerStart = lines.findIndex(
        (line, row) => row > laneHeaderRow && (line.includes("↑↓ task") || line.includes("esc / backspace")),
    )
    if (footerStart === -1) {
        push("footer-defect", "panel", "panel footer hints are missing or clipped")
    } else if (!lines.slice(footerStart).some((line) => line.includes("[ close ]"))) {
        push("footer-defect", "panel", "panel footer close control is missing or clipped")
    }
    const boardEnd = footerStart === -1 ? lines.length : footerStart
    const anchor = lanes[0].start
    let cardRows = 0
    const gutterRows: number[] = []
    const scrollbarColumn = cols - 2
    for (let row = laneHeaderRow + 1; row < boardEnd; row += 1) {
        const line = lines[row]
        if (line.trim().length === 0 || isScrollbarRow(line)) continue
        const verticalScrollbar = scrollbarColumn >= 0 && "█▀▄▌▐".includes(line[scrollbarColumn])
        for (let column = 0; column < cols; column += 1) {
            if (line[column] === " " || (verticalScrollbar && column === scrollbarColumn)) continue
            const offset = (((column - anchor) % LANE_STRIDE) + LANE_STRIDE) % LANE_STRIDE
            if (offset === LANE_STRIDE - 1) {
                push("card-spill", `row-${row}`, "content spills outside the whole-lane bounds")
                break
            }
            if (offset === 0 || offset === LANE_WIDTH - 1) {
                push("card-spill", `row-${row}`, "card content spills into the lane padding")
                break
            }
        }
        const rawGutter = line.indexOf(SELECTION_GUTTER)
        const gutterIndex = verticalScrollbar && rawGutter === scrollbarColumn ? -1 : rawGutter
        if (gutterIndex !== -1) {
            const gutterOffset = (((gutterIndex - anchor) % LANE_STRIDE) + LANE_STRIDE) % LANE_STRIDE
            if (gutterOffset !== TUI_LANE_PADDING) {
                push("selection-defect", `row-${row}`, "selection gutter is misaligned with a card row")
            }
        }
        for (const lane of lanes) {
            const contentEnd = Math.min(cols, lane.contentStart + LANE_WIDTH - 2 * TUI_LANE_PADDING)
            const slice = line.slice(lane.contentStart, contentEnd)
            if (isCardTitleRow(slice)) cardRows += 1
            if (slice.startsWith(`${SELECTION_GUTTER} `)) {
                gutterRows.push(row)
                if (!isCardTitleRow(slice)) {
                    push("selection-defect", `row-${row}`, "selected card gutter is misplaced")
                }
            }
        }
    }
    if (expectCards) {
        if (cardRows === 0) {
            push("missing-card", "panel", "populated panel frame has no flat card rows")
        }
        if (gutterRows.length === 0) {
            push("selection-defect", "panel", "populated panel frame has no selected-card gutter")
        } else if (gutterRows.length > 1) {
            push("selection-defect", `row-${gutterRows[1]}`, "multiple selected-card gutters are visible")
        }
    }
}

function analyzePopupFrame(lines: readonly string[], violations: VisualViolation[]): void {
    const push = (rule: string, key: string, message: string) => {
        violations.push({ rule, key, message })
    }
    let box: { top: number; bottom: number; left: number; right: number } | undefined
    for (let row = 0; row < lines.length && !box; row += 1) {
        const match = /┌─+┐/.exec(lines[row])
        if (!match || match[0].length < 40) continue
        const left = match.index
        const right = left + match[0].length - 1
        for (let candidate = row + 1; candidate < lines.length; candidate += 1) {
            const line = lines[candidate]
            if (line[left] === "└" && line[right] === "┘") {
                box = { top: row, bottom: candidate, left, right }
                if (!isFill(line, left + 1, right - 1, "─")) {
                    push("border-overlap", `popup@${row}`, "popup footer overlaps the bottom border")
                }
                break
            }
        }
        if (!box) {
            push("popup-overflow", `popup@${row}`, "popup bottom border is missing or overlapped")
        }
    }
    if (!box) {
        push("popup-overflow", "popup", "popup border is missing")
        return
    }
    for (let row = box.top + 1; row < box.bottom; row += 1) {
        const line = lines[row]
        if (line[box.left] !== "│" || line[box.right] !== "│") {
            push("border-overlap", `popup@${box.top}`, "popup content overlaps a side border")
            break
        }
    }
    for (let row = 0; row < lines.length; row += 1) {
        const line = lines[row]
        const hostOverlay = row === 0 && /^\s*\[ host panel: [a-z]+ \](?: \[ host route: [a-z]+ \])?\s*$/.test(line)
        if (hostOverlay) continue
        if (row < box.top || row > box.bottom) {
            if (line.trim().length > 0) {
                push("popup-overflow", `row-${row}`, "content is rendered outside the popup bounds")
            }
            continue
        }
        const outside = `${line.slice(0, box.left)}${line.slice(box.right + 1)}`
        if (outside.trim().length > 0) {
            push("popup-overflow", `row-${row}`, "content is rendered outside the popup bounds")
        }
    }
}

export type TuiLayoutOptions = {
    cols: number
    rows: number
    viewMode: "panel" | "popup"
    overlay?: boolean
    expectCards?: boolean
}

/** Deterministic terminal layout assertions over a captured terminal frame. */
export function analyzeTuiLayout(frame: string, options: TuiLayoutOptions): VisualViolation[] {
    const violations: VisualViolation[] = []
    const lines = frame.split("\n")
    if (lines.length > options.rows) {
        violations.push({
            rule: "frame-overflow",
            key: "frame",
            message: `frame has ${lines.length} rows, exceeding ${options.rows}`,
        })
    }
    for (let row = 0; row < lines.length; row += 1) {
        if (lines[row].length > options.cols) {
            violations.push({
                rule: "horizontal-overflow",
                key: `row-${row}`,
                message: `row width ${lines[row].length} exceeds ${options.cols} columns`,
            })
        }
    }
    if (options.overlay) return violations
    for (let row = 0; row < lines.length; row += 1) {
        if (hasBrokenBorder(lines[row], "└", "┘") || hasBrokenBorder(lines[row], "┌", "┐")) {
            violations.push({
                rule: "border-overlap",
                key: `row-${row}`,
                message: "text overlaps a box border",
            })
        }
    }
    if (options.viewMode === "popup") analyzePopupFrame(lines, violations)
    else analyzePanelFrame(lines, violations, options.expectCards === true, options.cols)
    return violations
}

/** Normalizes a captured terminal frame for stable, diffable text baselines. */
export function normalizeTuiFrame(frame: string): string {
    return frame
        .split("\n")
        .map((line) => line.replace(/[ \t]+$/, ""))
        .join("\n")
        .replace(/\n+$/, "")
}

/**
 * Renders a captured terminal frame as a reviewable standalone SVG screenshot.
 * Captured frames are plain text without ANSI color attributes, so every glyph
 * uses one high-contrast fill on a dark background; this supports geometry and
 * text review, while color and contrast review uses the GUI PNG screenshots.
 */
export function renderTerminalFrameSvg(frame: string, options: { cols: number; rows: number }): string {
    const lines = normalizeTuiFrame(frame).split("\n")
    const charWidth = 8.4
    const lineHeight = 18
    const padding = 12
    const width = Math.ceil(options.cols * charWidth + padding * 2)
    const height = Math.ceil(options.rows * lineHeight + padding * 2)
    const escaped = lines
        .map((line, index) => {
            const text = line.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;")
            const x = Array.from(line, (_, position) => (padding + position * charWidth).toFixed(1)).join(" ")
            const y = padding + (index + 1) * lineHeight - 4
            return `<text x="${x || padding.toFixed(1)}" y="${y}" xml:space="preserve">${text}</text>`
        })
        .join("\n")
    return [
        `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}">`,
        `<rect width="${width}" height="${height}" fill="#0b0f14"/>`,
        `<g fill="#d7dde5" font-family="Menlo, 'DejaVu Sans Mono', monospace" font-size="14">`,
        escaped,
        `</g>`,
        `</svg>`,
        ``,
    ].join("\n")
}
