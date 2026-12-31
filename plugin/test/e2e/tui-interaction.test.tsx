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
    const pattern = new RegExp(`(?:Asc ↑|Desc ↓)\\s+${sortLabel}\\s+3`)
    for (;;) {
        await host.screen.flush()
        const header = host.screen
            .lines()
            .find((line) => line.includes("Backlog") && (line.includes("Asc ↑") || line.includes("Desc ↓")))
        if (header && pattern.test(header)) return
        if (Date.now() >= deadline) {
            throw new Error(`missing Backlog sort header "${sortLabel}" in the rendered TUI.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function waitForTopologicalBacklogHeader(host: TuiTerminalHost, timeoutMs = 15000): Promise<void> {
    const deadline = Date.now() + timeoutMs
    for (;;) {
        await host.screen.flush()
        const header = host.screen
            .lines()
            .find((line) => line.includes("Backlog") && line.includes("Topological sort 3"))
        if (header && !header.includes("Asc ↑") && !header.includes("Desc ↓")) return
        if (Date.now() >= deadline) {
            throw new Error(`missing fixed-direction topological Backlog header.\n${host.text()}`)
        }
        await host.wait(20)
    }
}

async function openBacklogSortDialog(host: TuiTerminalHost): Promise<void> {
    const sortLabel = await locate(host, "Last changed", 0)
    host.press(sortLabel)
    await host.sync()
    host.release(sortLabel)
    await host.sync()
    await host.waitForText("Sort Backlog")
    await waitForFocused(host, "Last changed")
}

async function openAttachments(host: TuiTerminalHost): Promise<void> {
    host.key("enter")
    await host.waitForText("▌ Metadata")
    for (let step = 0; step < 36; step += 1) host.key("down")
    await host.sync()
    await host.waitForText("Attachments (2)")
    await host.waitForText("diagram.png")
    await host.waitForText("notes.txt")
}

async function selectNotesAttachment(host: TuiTerminalHost): Promise<void> {
    host.write("]")
    await host.waitForText("▸ notes.txt")
}

async function prepareAttachPrompt(host: TuiTerminalHost): Promise<void> {
    await openAttachments(host)
    host.write("u")
    await host.waitForText("Attachment path")
    await host.waitForText("/path/to/file")
    host.write("package.json")
    await host.waitForText("package.json")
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
            const sortLabel = await locate(host, "Last changed", 0)

            // Act
            host.press(sortLabel)
            await host.sync()

            // Assert
            await host.screen.flush()
            expect(host.text()).not.toContain("Sort Backlog")
            expect(host.findText("Last changed", 0)).toBeDefined()
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "keeps the sort dialog open after a full mouse press and release",
        async () => {
            // Arrange
            const host = await openBoard()
            const sortLabel = await locate(host, "Last changed", 0)
            host.press(sortLabel)
            await host.sync()

            // Act
            host.release(sortLabel)
            await host.sync()

            // Assert
            await host.screen.flush()
            expect(host.text()).toContain("Sort Backlog")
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
            await host.waitForTextGone("Sort Backlog")
            await waitForBacklogSortHeader(host, "Priority")
            await waitForCardOrder(host, ["T-0102", "T-0103", "T-0101"])
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "applies the topological sort chosen with the mouse and orders prerequisites first",
        async () => {
            // Arrange
            const host = await openBoard()
            await openBacklogSortDialog(host)
            const option = await locate(host, "Topological sort", 0)

            // Act
            host.click(option)

            // Assert
            await host.waitForTextGone("Sort Backlog")
            await waitForTopologicalBacklogHeader(host)
            await waitForCardOrder(host, ["T-0102", "T-0101", "T-0103"])
            await host.screen.flush()
            expect(host.text()).not.toContain("Asc ↑")
            expect(host.text()).not.toContain("Desc ↓")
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
            await host.waitForTextGone("Sort Backlog")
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
            expect(body).toContain("In progress")
            expect(body).not.toContain("Doing")
            expect(body).toContain("T-0101")
            expect(body).toContain("T-0102")
            expect(body).toContain("T-0201")
            expect(body).toContain("T-0203")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the backlog sort dialog with the keyboard shortcut",
        async () => {
            // Arrange
            const host = await openBoard()

            // Act
            host.write("s")

            // Assert
            await host.waitForText("Sort Backlog")
            await waitForFocused(host, "Last changed")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "flips the column sort direction with the keyboard shortcut",
        async () => {
            // Arrange
            const host = await openBoard()
            await host.waitForText("Desc ↓ Last changed 3")

            // Act
            host.write("d")

            // Assert
            await waitForBacklogSortHeader(host, "Last changed")
            await waitForCardOrder(host, ["T-0101", "T-0103", "T-0102"])
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "toggles sort linking with the keyboard shortcut",
        async () => {
            // Arrange
            const host = await openBoard()
            await host.waitForText("[ Link sorts: on ]")

            // Act
            host.write("y")

            // Assert
            await host.waitForText("[ Link sorts: off ]")
            await host.screen.flush()
            expect(host.text()).toContain("[ Link sorts: off ]")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "scrolls the selected card fully into view above the horizontal scrollbar",
        async () => {
            // Arrange
            const host = await launchTuiHost({ cols: 150, rows: 24, timeoutMs: 15000 })
            hosts.push(host)
            await host.waitForText("Fleet board")
            await host.waitForText("T-0102")

            // Act
            host.key("down")
            await host.sync()

            // Assert
            await host.waitForText("T-0103")
            await host.screen.flush()
            const titleRow = host.findText("T-0103")?.row
            if (titleRow === undefined) throw new Error(`missing selected card.\n${host.text()}`)
            const lines = host.screen.lines()
            const titleIndex = titleRow - 1
            expect(lines[titleIndex]).toContain("▌ ◌ T-0103  Backlog gamma with an")
            expect(lines[titleIndex - 1].trim()).toBe("")
            expect(lines[titleIndex + 1]).toContain("intentionally long…")
            expect(lines[titleIndex + 2]).toContain("P20 · S · standard · @coordinato…")
            expect(lines[titleIndex + 3]).toContain("#42-with-a-very-long-sync-refere…")
            expect(lines[titleIndex + 4]).toContain("owner coordinator-with-a-long-na…")
            const scrollbar = lines.findIndex((line, index) => index > titleIndex && line.includes("████"))
            expect(scrollbar).toBeGreaterThan(titleIndex + 4)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "clamps the popup view to a small terminal viewport without clipping borders",
        async () => {
            // Arrange
            const host = await launchTuiHost({ cols: 20, rows: 12, timeoutMs: 15000 })
            hosts.push(host)
            await host.waitForText("[ tick ]")

            // Act
            host.write("v")

            // Assert
            await host.waitForText("[ view: popup ]")
            await host.screen.flush()
            const lines = host.screen.lines()
            expect(lines).toHaveLength(12)
            expect(lines[0]).toMatch(/^┌.*┐$/)
            expect(lines[11]).toMatch(/^└.*┘$/)
            expect(lines[1]).toMatch(/^│.*│$/)
            expect(lines[10]).toMatch(/^│.*│$/)
            for (const line of lines) expect(Array.from(line).length).toBeLessThanOrEqual(20)
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "selects the next attachment with the keyboard",
        async () => {
            // Arrange
            const host = await openBoard()
            await openAttachments(host)

            // Act
            host.write("]")

            // Assert
            await host.waitForText("▸ notes.txt")
            await host.waitForTextGone("▸ diagram.png")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "selects the previous attachment with the keyboard",
        async () => {
            // Arrange
            const host = await openBoard()
            await openAttachments(host)
            await selectNotesAttachment(host)

            // Act
            host.write("[")

            // Assert
            await host.waitForText("▸ diagram.png")
            await host.waitForTextGone("▸ notes.txt")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the remove confirmation for the selected attachment",
        async () => {
            // Arrange
            const host = await openBoard()
            await openAttachments(host)
            await selectNotesAttachment(host)

            // Act
            host.write("x")

            // Assert
            await host.waitForText("Remove attachment")
            await host.waitForText("Remove notes.txt?")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "removes the selected attachment after confirmation",
        async () => {
            // Arrange
            const host = await openBoard()
            await openAttachments(host)
            await selectNotesAttachment(host)
            host.write("x")
            await host.waitForText("Remove notes.txt?")

            // Act
            host.key("enter")

            // Assert
            await host.waitForTextGone("Remove attachment")
            await host.waitForText("Attachments (1)")
            await host.waitForTextGone("notes.txt")
            await host.waitForText("diagram.png")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "opens the attachment path prompt with the add shortcut",
        async () => {
            // Arrange
            const host = await openBoard()
            await openAttachments(host)

            // Act
            host.write("u")

            // Assert
            await host.waitForText("Attachment path")
            await host.waitForText("/path/to/file")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "adds a local file attachment through the path prompt",
        async () => {
            // Arrange
            const host = await openBoard()
            await prepareAttachPrompt(host)

            // Act
            host.key("enter")

            // Assert
            await host.waitForTextGone("Attachment path")
            await host.waitForText("Attachments (3)")
            await host.waitForText("package.json · application/json")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows the link sorts wording in the TUI help dialog",
        async () => {
            // Arrange
            const host = await openBoard()

            // Act
            host.write("?")

            // Assert
            await host.waitForText("Fleet: TUI help")
            await host.waitForText("y link sorts")
            await host.screen.flush()
            expect(host.text()).toContain("y link sorts")
            expect(host.text()).not.toContain("y sort sync")
        },
        TEST_TIMEOUT_MS,
    )

    it(
        "shows workspace context and orchestrator wording in the TUI help dialog",
        async () => {
            // Arrange
            const host = await openBoard()

            // Act
            host.write("?")

            // Assert
            await host.waitForText("Fleet: TUI help")
            await host.waitForText("c orchestrator")
            await host.waitForText("workspace context")
            await host.screen.flush()
            expect(host.text()).toContain("/fleet context       workspace context")
            expect(host.text()).toContain("direction · y link sorts · l loop · c orchestrator.")
            expect(host.text()).not.toContain("c coordinator")
        },
        TEST_TIMEOUT_MS,
    )
})
