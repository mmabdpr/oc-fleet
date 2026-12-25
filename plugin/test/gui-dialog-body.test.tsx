import { describe, expect, it } from "vitest"
import { readFileSync } from "node:fs"
import { join } from "node:path"
import { render } from "solid-js/web"
import { DialogBody } from "../src/gui-dialog-body.tsx"

describe("DialogBody", () => {
    it("renders its page inside one keyboard-focusable region", () => {
        // Arrange
        const container = document.createElement("div")
        document.body.append(container)

        // Act
        const dispose = render(
            () => (
                <DialogBody>
                    <p data-key="page-end">end of a long page</p>
                </DialogBody>
            ),
            container,
        )

        // Assert
        const body = container.querySelector<HTMLElement>('[data-key="fleet-dialog-body"]')
        expect(body?.tabIndex).toBe(0)
        expect(body?.querySelector('[data-key="page-end"]')?.textContent).toBe("end of a long page")
        dispose()
        container.remove()
    })

    it("wraps every plugin-owned host dialog page so new dialogs scroll by construction", () => {
        // Arrange
        const source = readFileSync(join(process.cwd(), "src/gui.tsx"), "utf8")

        // Act
        const dialogs = source.split("<ctx.ui.Dialog").slice(1)

        // Assert
        expect(dialogs.length).toBeGreaterThan(0)
        for (const dialog of dialogs) {
            expect(dialog.split("</ctx.ui.Dialog>")[0]).toContain("<DialogBody>")
        }
    })
})
