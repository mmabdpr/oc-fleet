import { configDefaults, defineConfig } from "vitest/config"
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

// vite-plugin-solid compiles the TSX with Babel before Vite's esbuild pass.
// esbuild then reads tsconfig's jsx: "preserve" together with the line-1
// @jsxImportSource pragma in the TUI source and warns that an import source
// requires the automatic transform. Pin esbuild to the automatic OpenTUI
// runtime the compiled output already uses so the pass stays consistent.
const openTuiJsxTransform = {
    name: "opentui-jsx-transform",
    config() {
        return {
            esbuild: {
                jsx: "automatic" as const,
                jsxImportSource: "@opentui/solid",
            },
        }
    },
}

// Each of these suites starts a real browser or terminal host and waits for it
// under a fixed deadline. They run one file at a time, after the other suites,
// so a cold host does not compete with the rest of the same run for the CPU.
const liveUiSuites = [
    "test/e2e/desktop-interaction.test.tsx",
    "test/e2e/desktop-workflow.test.tsx",
    "test/e2e/gui-dialog-scroll.test.tsx",
    "test/e2e/gui-presentation-regression.test.tsx",
    "test/e2e/tui-interaction.test.tsx",
    "test/e2e/tui-workflow.test.tsx",
    "test/e2e/visual-regression.test.tsx",
]

export default defineConfig({
    plugins: [tuiTestInterop, solid(), openTuiJsxTransform],
    test: {
        environment: "jsdom",
        setupFiles: ["./test/setup.ts"],
        // `extends: true` merges arrays with the settings above, so `include`
        // is set per project only.
        projects: [
            {
                extends: true,
                test: {
                    name: "parallel",
                    include: ["test/**/*.test.tsx"],
                    exclude: [...configDefaults.exclude, ...liveUiSuites],
                    sequence: { groupOrder: 0 },
                },
            },
            {
                extends: true,
                test: {
                    name: "live-ui",
                    include: liveUiSuites,
                    fileParallelism: false,
                    sequence: { groupOrder: 1 },
                },
            },
        ],
    },
})
