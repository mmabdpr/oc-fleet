import { defineConfig } from "vitest/config"
import solid from "vite-plugin-solid"

// Vite's module runner wraps every ESM export of a tested module in a generated
// TDZ guard. The TUI default export is exercised through CJS interop instead so
// the generated guard is not part of the module under test.
const tuiTestInterop = {
    name: "tui-test-interop",
    enforce: "pre" as const,
    transform(code: string, id: string) {
        if (!id.endsWith("/src/tui.tsx")) return
        const transformed = code.replace("export default Plugin.define({", "module.exports = Plugin.define({")
        if (transformed === code) throw new Error("the TUI default export no longer matches the test interop")
        return transformed
    },
}

export default defineConfig({
    plugins: [tuiTestInterop, solid()],
    test: {
        environment: "jsdom",
        include: ["test/**/*.test.tsx"],
        setupFiles: ["./test/setup.ts"],
    },
})
