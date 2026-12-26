import { afterEach } from "vitest"

afterEach(() => {
    // Node-environment suites have no document to reset.
    if (typeof document !== "undefined") document.body.replaceChildren()
})
