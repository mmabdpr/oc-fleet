/** Input sequences a real terminal sends to the TUI. */

export type NamedKey = "up" | "down" | "left" | "right" | "enter" | "escape"

const NAMED_KEYS: Record<NamedKey, string> = {
    up: "\x1b[A",
    down: "\x1b[B",
    right: "\x1b[C",
    left: "\x1b[D",
    enter: "\r",
    escape: "\x1b",
}

/** Encode a named key the way a VT100-compatible terminal reports it. */
export function namedKeySequence(key: NamedKey): string {
    return NAMED_KEYS[key]
}

function assertCoordinate(value: number, name: string): void {
    if (!Number.isInteger(value) || value < 1) {
        throw new RangeError(`${name} must be a positive integer, received ${value}`)
    }
}

/** Encode a left-button press at a 1-based terminal cell. */
export function mousePressSequence(column: number, row: number): string {
    assertCoordinate(column, "column")
    assertCoordinate(row, "row")
    return `\x1b[<0;${column};${row}M`
}

/** Encode the matching left-button release at a 1-based terminal cell. */
export function mouseReleaseSequence(column: number, row: number): string {
    assertCoordinate(column, "column")
    assertCoordinate(row, "row")
    return `\x1b[<0;${column};${row}m`
}
