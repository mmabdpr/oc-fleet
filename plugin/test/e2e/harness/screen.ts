import xterm from "@xterm/headless"

export type ScreenPoint = {
    column: number
    row: number
}

export type TerminalScreen = {
    feed(data: string): void
    flush(): Promise<void>
    lines(): string[]
    text(): string
    find(needle: string, occurrence?: number): ScreenPoint | undefined
    dispose(): void
}

function findTextInCellRows(
    rows: readonly (readonly string[])[],
    needle: string,
    occurrence = 0,
): ScreenPoint | undefined {
    if (needle.length === 0) throw new RangeError("needle must not be empty")
    if (!Number.isInteger(occurrence) || occurrence < 0) {
        throw new RangeError(`occurrence must be a non-negative integer, received ${occurrence}`)
    }
    let remaining = occurrence
    for (let rowIndex = 0; rowIndex < rows.length; rowIndex += 1) {
        const cells = rows[rowIndex]
        let text = ""
        const columns: number[] = []
        for (let cellIndex = 0; cellIndex < cells.length; cellIndex += 1) {
            const chars = cells[cellIndex]
            // Wide glyphs occupy a second spacer cell whose text is empty; the
            // following cell keeps its real terminal column.
            if (chars.length === 0) continue
            text += chars
            for (let unit = 0; unit < chars.length; unit += 1) columns.push(cellIndex + 1)
        }
        let from = 0
        for (;;) {
            const index = text.indexOf(needle, from)
            if (index === -1) break
            if (remaining === 0) return { column: columns[index], row: rowIndex + 1 }
            remaining -= 1
            from = index + 1
        }
    }
    return undefined
}

/** Locate the nth occurrence of text in terminal rows, returning 1-based cell coordinates. */
export function findTextInLines(lines: readonly string[], needle: string, occurrence = 0): ScreenPoint | undefined {
    return findTextInCellRows(
        lines.map((line) => Array.from(line)),
        needle,
        occurrence,
    )
}

/**
 * Owned adapter over a headless terminal emulator. Output from the PTY is fed
 * into the emulator, and emulator replies (terminal capability queries) are
 * handed back to the caller's writer.
 */
export function createTerminalScreen(
    options: { cols: number; rows: number },
    writeResponse: (data: string) => void,
): TerminalScreen {
    const { Terminal } = xterm
    const terminal = new Terminal({
        cols: options.cols,
        rows: options.rows,
        allowProposedApi: true,
        scrollback: 0,
    })
    const responseSubscription = terminal.onData((data) => writeResponse(data))

    return {
        feed(data) {
            terminal.write(data)
        },
        flush() {
            return new Promise<void>((resolve) => {
                terminal.write("", () => resolve())
            })
        },
        lines() {
            const rows: string[] = []
            for (let row = 0; row < options.rows; row += 1) {
                rows.push(terminal.buffer.active.getLine(row)!.translateToString(true))
            }
            return rows
        },
        text() {
            return this.lines().join("\n")
        },
        find(needle, occurrence) {
            const rows: string[][] = []
            for (let row = 0; row < options.rows; row += 1) {
                const line = terminal.buffer.active.getLine(row)!
                const cells: string[] = []
                for (let column = 0; column < line.length; column += 1) {
                    const cell = line.getCell(column)!
                    const chars = cell.getChars()
                    // Wide glyphs occupy a width-0 continuation cell with no
                    // text, which findTextInCellRows skips so the next cell
                    // keeps its terminal column. Unwritten width-1 cells are
                    // blanks and read as spaces, matching text().
                    cells.push(chars.length === 0 && cell.getWidth() > 0 ? " " : chars)
                }
                rows.push(cells)
            }
            return findTextInCellRows(rows, needle, occurrence)
        },
        dispose() {
            responseSubscription.dispose()
            terminal.dispose()
        },
    }
}
