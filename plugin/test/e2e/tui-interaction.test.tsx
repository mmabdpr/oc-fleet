import { afterEach, describe, expect, it } from "vitest"
import { launchTuiHost, type TuiTerminalHost } from "./harness/terminal-host.ts"
import type { ScreenPoint } from "./harness/screen.ts"

const hosts: TuiTerminalHost[] = []

async function openBoard(): Promise<TuiTerminalHost> {
    const host = launchTuiHost({ timeoutMs: 15000 })
    hosts.push(host)
    await host.waitForText("Fleet board")
    await host.waitForText("T-0102")
    return host
}

async function locate(host: TuiTerminalHost, needle: string, occurrence = 0): Promise<ScreenPoint> {
    await host.screen.flush()
    const point = host.findText(needle, occurrence)
    if (!point) throw new Error(`missing "${needle}" in the rendered TUI.\n${host.text()}`)
    return point
}

async function openBacklogSortDialog(host: TuiTerminalHost): Promise<void> {
    const sortLabel = await locate(host, "Changed", 0)
    host.press(sortLabel)
    await host.wait(150)
    host.release(sortLabel)
    await host.waitForText("Sort backlog")
}

afterEach(async () => {
    while (hosts.length > 0) await hosts.pop()?.dispose()
})

describe("TUI interaction through a real terminal", () => {
    it("does not open the sort dialog on mouse press alone", async () => {
        // Arrange
        const host = await openBoard()
        const sortLabel = await locate(host, "Changed", 0)

        // Act
        host.press(sortLabel)

        // Assert
        await host.wait(200)
        await host.screen.flush()
        expect(host.text()).not.toContain("Sort backlog")
        expect(host.findText("Changed", 0)).toBeDefined()
    })

    it("keeps the sort dialog open after a full mouse press and release", async () => {
        // Arrange
        const host = await openBoard()
        const sortLabel = await locate(host, "Changed", 0)

        // Act
        host.press(sortLabel)
        await host.wait(150)
        host.release(sortLabel)

        // Assert
        await host.waitForText("Sort backlog")
        await host.wait(200)
        await host.screen.flush()
        expect(host.text()).toContain("Sort backlog")
        expect(host.text()).toContain("Default order")
        expect(host.text()).toContain("Priority")
    })

    it("applies a sort choice selected with the mouse", async () => {
        // Arrange
        const host = await openBoard()
        await openBacklogSortDialog(host)
        const option = await locate(host, "Priority", 0)

        // Act
        host.click(option)

        // Assert
        await host.waitForTextGone("Sort backlog")
        await host.waitForText("↑")
        await host.screen.flush()
        const alpha = host.findText("T-0101")
        const beta = host.findText("T-0102")
        expect(alpha).toBeDefined()
        expect(beta).toBeDefined()
        expect(alpha!.row).toBeLessThan(beta!.row)
    })

    it("applies a sort choice selected with the keyboard", async () => {
        // Arrange
        const host = await openBoard()
        await openBacklogSortDialog(host)

        // Act
        host.key("down")
        await host.wait(50)
        host.key("enter")

        // Assert
        await host.waitForTextGone("Sort backlog")
        await host.waitForText("↑")
        await host.screen.flush()
        const alpha = host.findText("T-0101")
        const beta = host.findText("T-0102")
        expect(alpha).toBeDefined()
        expect(beta).toBeDefined()
        expect(alpha!.row).toBeLessThan(beta!.row)
    })

    it("toggles the board view with a keyboard shortcut", async () => {
        // Arrange
        const host = await openBoard()

        // Act
        host.write("v")

        // Assert
        await host.waitForText("[ view: popup ]")
        await host.screen.flush()
        expect(host.text()).toContain("[ view: popup ]")
    })
})
