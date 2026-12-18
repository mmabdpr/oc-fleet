import { afterEach, describe, expect, it } from "vitest"
import { launchTuiHost, supportsRealTerminalHost, type TuiTerminalHost } from "./harness/terminal-host.ts"
import type { ScreenPoint } from "./harness/screen.ts"

const TEST_TIMEOUT_MS = 45000
const hosts: TuiTerminalHost[] = []

async function openBoard(): Promise<TuiTerminalHost> {
    const host = await launchTuiHost({ timeoutMs: 15000 })
    hosts.push(host)
    await host.waitForText("Fleet board")
    await host.waitForText("T-0102")
    // Wait for the status-driven header block before locating cards so a
    // click never uses coordinates from the pre-status loading frame.
    await host.waitForText("needs tick: no")
    return host
}

async function locate(host: TuiTerminalHost, needle: string, occurrence = 0): Promise<ScreenPoint> {
    await host.screen.flush()
    const point = host.findText(needle, occurrence)
    if (!point) throw new Error(`missing "${needle}" in the rendered TUI.\n${host.text()}`)
    return point
}

async function waitForFocused(host: TuiTerminalHost, label: string, timeoutMs = 15000): Promise<void> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        await host.screen.flush()
        if (host.screen.lines().some((line) => line.includes("┃") && line.includes(label))) return
        if (Date.now() >= deadline) {
            throw new Error(`timed out waiting for "${label}" to be focused in the sort dialog.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function waitForCardOrder(host: TuiTerminalHost, ids: readonly string[], timeoutMs = 15000): Promise<void> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        await host.screen.flush()
        const rows = ids.map((id) => host.findText(id)?.row)
        if (rows.every((row): row is number => row !== undefined)) {
            const ordered = rows.every((row, index) => index === 0 || rows[index - 1] < row)
            if (ordered && new Set(rows).size === ids.length) return
        }
        if (Date.now() >= deadline) {
            throw new Error(`timed out waiting for card order ${ids.join(", ")}.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function waitForBacklogSortHeader(host: TuiTerminalHost, sortLabel: string, timeoutMs = 15000): Promise<void> {
    const deadline = Date.now() + timeoutMs
    const pattern = new RegExp(`↑\\s+${sortLabel}\\s+3`)
    for (;;) {
        await host.screen.flush()
        const header = host.screen.lines().find((line) => line.includes("Backlog") && line.includes("↑"))
        if (header && pattern.test(header)) return
        if (Date.now() >= deadline) {
            throw new Error(`missing Backlog sort header "${sortLabel}" in the rendered TUI.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function openBacklogSortDialog(host: TuiTerminalHost): Promise<void> {
    const sortLabel = await locate(host, "Changed", 0)
    host.press(sortLabel)
    await host.sync()
    host.release(sortLabel)
    await host.sync()
    await host.waitForText("Sort backlog")
    await waitForFocused(host, "Last changed")
}

afterEach(async () => {
    while (hosts.length > 0) await hosts.pop()?.dispose()
})

describe.skipIf(!supportsRealTerminalHost(process.platform))("TUI interaction through a real terminal", () => {
    it(
        "does not open the sort dialog on mouse press alone",
        async () => {
            // Arrange
            const host = await openBoard()
            const sortLabel = await locate(host, "Changed", 0)

            // Act
            host.press(sortLabel)
            await host.sync()

            // Assert
            await host.screen.flush()
            expect(host.text()).not.toContain("Sort backlog")
            expect(host.findText("Changed", 0)).toBeDefined()
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps the sort dialog open after a full mouse press and release",
        async () => {
            // Arrange
            const host = await openBoard()
            const sortLabel = await locate(host, "Changed", 0)
            host.press(sortLabel)
            await host.sync()

            // Act
            host.release(sortLabel)
            await host.sync()

            // Assert
            await host.screen.flush()
            expect(host.text()).toContain("Sort backlog")
            expect(host.text()).toContain("Default order")
            expect(host.text()).toContain("Priority")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "applies a sort choice selected with the mouse",
        async () => {
            // Arrange
            const host = await openBoard()
            await openBacklogSortDialog(host)
            const option = await locate(host, "Priority", 0)

            // Act
            host.click(option)

            // Assert
            await host.waitForTextGone("Sort backlog")
            await waitForBacklogSortHeader(host, "P")
            await waitForCardOrder(host, ["T-0101", "T-0103", "T-0102"])
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "applies a sort choice selected with the keyboard",
        async () => {
            // Arrange
            const host = await openBoard()
            await openBacklogSortDialog(host)
            await waitForFocused(host, "Last changed")
            host.key("down")
            await host.sync()
            await waitForFocused(host, "Title")

            // Act
            host.key("enter")

            // Assert
            await host.waitForTextGone("Sort backlog")
            await waitForBacklogSortHeader(host, "Title")
            await waitForCardOrder(host, ["T-0101", "T-0102", "T-0103"])
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "toggles the board view with a keyboard shortcut",
        async () => {
            // Arrange
            const host = await openBoard()
            await host.waitForText("[ host panel: panel ]")

            // Act
            host.write("v")

            // Assert
            await host.waitForText("[ view: popup ]")
            await host.waitForText("[ host panel: fullscreen ]")
            await host.screen.flush()
            expect(host.text()).toContain("[ view: popup ]")
            expect(host.text()).toContain("[ host panel: fullscreen ]")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps populated lanes and cards after a keyboard refresh",
        async () => {
            // Arrange
            const host = await openBoard()
            await host.waitForText("T-0201")

            // Act
            host.write("r")
            await host.sync()
            await host.wait(100)
            await host.sync()

            // Assert
            await host.screen.flush()
            const body = host.text()
            expect(body).toContain("Backlog")
            expect(body).toContain("Ready")
            expect(body).toContain("Doing")
            expect(body).toContain("T-0101")
            expect(body).toContain("T-0102")
            expect(body).toContain("T-0201")
            expect(body).toContain("T-0203")
        },
        TEST_TIMEOUT_MS,
    )
})
