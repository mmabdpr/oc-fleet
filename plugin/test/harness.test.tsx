import { createSignal } from "solid-js"
import { render } from "solid-js/web"
import { describe, expect, it } from "vitest"

function Counter() {
    const [count, setCount] = createSignal(0)

    return (
        <button type="button" onClick={() => setCount((value) => value + 1)}>
            clicked {count()} times
        </button>
    )
}

describe("JSX test harness", () => {
    it("renders a Solid component into a real DOM", () => {
        const container = document.createElement("div")
        document.body.append(container)
        const dispose = render(() => <Counter />, container)

        try {
            const button = container.querySelector("button")
            expect(button).not.toBeNull()
            expect(button?.textContent).toBe("clicked 0 times")

            button?.click()
            expect(button?.textContent).toBe("clicked 1 times")
        } finally {
            dispose()
        }
    })
})
