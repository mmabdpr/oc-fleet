import { normalizeTuiFrame, type VisualGeometry } from "./visual-layout.ts"

const COLUMN_KEY = /^fleet-column-(backlog|ready|doing|review|blocked|done|cancelled)$/
const CARD_KEY = /^fleet-card-T-\d+$/

export type GuiColumnBaseline = {
    id: string
    width: number
    cardIds: string[]
}

export type GuiLayoutBaseline = {
    scenario: string
    viewportWidth: number
    panelWidth: number
    columns: GuiColumnBaseline[]
    keys: string[]
}

function ancestorKeys(elements: Map<string, VisualGeometry["elements"][number]>, parentKey?: string): string[] {
    const keys: string[] = []
    let key = parentKey
    while (key) {
        keys.push(key)
        key = elements.get(key)?.parentKey
    }
    return keys
}

/**
 * Extracts the platform-tolerant GUI layout fingerprint stored as a reviewed
 * baseline. Font-dependent heights and exact text widths are excluded; column
 * widths, card placement, structural keys, and container widths are retained.
 */
export function guiLayoutBaseline(scenario: string, geometry: VisualGeometry): GuiLayoutBaseline {
    const elements = new Map<string, VisualGeometry["elements"][number]>()
    for (const element of geometry.elements) elements.set(element.key, element)
    const container =
        elements.get("host-panel") ??
        elements.get("host-dialog-board") ??
        elements.get("host-dialog-task-frame") ??
        elements.get("host-dialog-task")
    const columns = geometry.elements
        .filter((element) => COLUMN_KEY.test(element.key))
        .map((column) => ({
            id: column.key.slice("fleet-column-".length),
            width: Math.round(column.rect.width),
            cardIds: geometry.elements
                .filter(
                    (element) =>
                        CARD_KEY.test(element.key) && ancestorKeys(elements, element.parentKey).includes(column.key),
                )
                .map((card) => card.key.slice("fleet-card-".length)),
        }))
    return {
        scenario,
        viewportWidth: Math.round(geometry.viewport.width),
        panelWidth: Math.round(container?.rect.width ?? 0),
        columns,
        keys: [...new Set(geometry.elements.map((element) => element.key))].sort(),
    }
}

/** Compares reviewed GUI layout fingerprints with a documented pixel tolerance. */
export function diffGuiBaseline(expected: GuiLayoutBaseline, actual: GuiLayoutBaseline, tolerance: number): string[] {
    const differences: string[] = []
    if (expected.scenario !== actual.scenario) {
        differences.push(`scenario differs: expected ${expected.scenario}, got ${actual.scenario}`)
    }
    if (Math.abs(expected.viewportWidth - actual.viewportWidth) > tolerance) {
        differences.push(`viewport width differs: expected ${expected.viewportWidth}, got ${actual.viewportWidth}`)
    }
    if (Math.abs(expected.panelWidth - actual.panelWidth) > tolerance) {
        differences.push(`panel width differs: expected ${expected.panelWidth}, got ${actual.panelWidth}`)
    }
    if (expected.columns.length !== actual.columns.length) {
        differences.push(`column count differs: expected ${expected.columns.length}, got ${actual.columns.length}`)
    }
    const shared = Math.min(expected.columns.length, actual.columns.length)
    for (let index = 0; index < shared; index += 1) {
        const left = expected.columns[index]
        const right = actual.columns[index]
        if (left.id !== right.id) {
            differences.push(`column ${index} id differs: expected ${left.id}, got ${right.id}`)
        }
        if (Math.abs(left.width - right.width) > tolerance) {
            differences.push(`column ${left.id} width differs: expected ${left.width}, got ${right.width}`)
        }
        if (left.cardIds.join(",") !== right.cardIds.join(",")) {
            differences.push(
                `column ${left.id} cards differ: expected [${left.cardIds.join(", ")}], got [${right.cardIds.join(", ")}]`,
            )
        }
    }
    const missing = expected.keys.filter((key) => !actual.keys.includes(key))
    const unexpected = actual.keys.filter((key) => !expected.keys.includes(key))
    if (missing.length > 0 || unexpected.length > 0) {
        differences.push(
            `rendered element keys differ: missing [${missing.join(", ")}], unexpected [${unexpected.join(", ")}]`,
        )
    }
    return differences
}

/** Compares normalized terminal frames against a reviewed text snapshot. */
export function diffTuiBaseline(expected: string, actual: string): string[] {
    const left = normalizeTuiFrame(expected)
    const right = normalizeTuiFrame(actual)
    if (left === right) return []
    const leftLines = left.split("\n")
    const rightLines = right.split("\n")
    const count = Math.max(leftLines.length, rightLines.length)
    const differences: string[] = []
    for (let index = 0; index < count; index += 1) {
        const expectedLine = leftLines[index] ?? ""
        const actualLine = rightLines[index] ?? ""
        if (expectedLine !== actualLine) {
            differences.push(
                `line ${index + 1}: expected ${JSON.stringify(expectedLine)}, got ${JSON.stringify(actualLine)}`,
            )
        }
    }
    return differences
}
