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

/** Locate the nth occurrence of text in terminal rows, returning 1-based cell coordinates. */
export function findTextInLines(lines: readonly string[], needle: string, occurrence = 0): ScreenPoint | undefined {
    if (needle.length === 0) throw new RangeError("needle must not be empty")
    if (!Number.isInteger(occurrence) || occurrence < 0) {
        throw new RangeError(`occurrence must be a non-negative integer, received ${occurrence}`)
    }
    let remaining = occurrence
    for (let rowIndex = 0; rowIndex < lines.length; rowIndex += 1) {
        const line = lines[rowIndex]
        let from = 0
        for (;;) {
            const columnIndex = line.indexOf(needle, from)
            if (columnIndex === -1) break
            if (remaining === 0) return { column: columnIndex + 1, row: rowIndex + 1 }
            remaining -= 1
            from = columnIndex + 1
        }
    }
    return undefined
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
            return findTextInLines(this.lines(), needle, occurrence)
        },
        dispose() {
            responseSubscription.dispose()
            terminal.dispose()
        },
    }
}
