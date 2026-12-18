/* eslint-disable */
import path from "node:path"
import fs from "node:fs"
import { fileURLToPath } from "node:url"
import { createSolidTransformPlugin } from "@opentui/solid/bun-plugin"

const checkout = process.argv[2] ?? process.env.OPENCODE_SRC
if (!checkout) {
    console.error("usage: bun build.mjs <path-to-opencode-v2.5.1-checkout>")
    process.exit(2)
}

const here = path.dirname(fileURLToPath(import.meta.url))
const root = fs.realpathSync(path.join(path.resolve(checkout), "packages/tui/src"))
const entry = path.join(here, "host-entry.jsx")
const slotProvider = path.join(here, "slot-provider.jsx")

const stubs = {
    [`${root}/context/client.tsx`]: `export const useClient = () => { throw new Error("useClient unavailable") }`,
    [`${root}/context/data.tsx`]: `export const useData = () => { throw new Error("useData unavailable") }`,
    [`${root}/context/route.tsx`]: `export const useRoute = () => { throw new Error("useRoute unavailable") }`,
    [`${root}/context/runtime.tsx`]: `export const useTuiApp = () => { throw new Error("useTuiApp unavailable") }
export const useTuiPaths = () => { throw new Error("useTuiPaths unavailable") }
export const useTuiTerminalEnvironment = () => { throw new Error("unavailable") }
export const useTuiStartup = () => { throw new Error("unavailable") }
export const useTuiLifecycle = () => { throw new Error("unavailable") }`,
    [`${root}/context/location.tsx`]: `export const useLocation = () => { throw new Error("useLocation unavailable") }`,
    [`${root}/context/attention.tsx`]: `export const useAttention = () => { throw new Error("useAttention unavailable") }`,
    [`${root}/context/storage.tsx`]: `export const useStorage = () => { throw new Error("useStorage unavailable") }
export const useStorageOptional = () => undefined`,
    [`${root}/context/session-tabs.tsx`]: `export const useSessionTabs = () => { throw new Error("useSessionTabs unavailable") }`,
    [`${root}/context/local.tsx`]: `export const useLocal = () => { throw new Error("useLocal unavailable") }`,
}

function resolveUpstream(specifier) {
    const base = path.join(root, specifier.slice("@opencode-tui/".length))
    for (const candidate of [base, `${base}.tsx`, `${base}.ts`, `${base}/index.tsx`, `${base}/index.ts`]) {
        if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) return candidate
    }
    return undefined
}

const plugin = {
    name: "opencode-host-subset",
    setup(build) {
        build.onResolve({ filter: /^@opencode-tui\// }, (args) => {
            const resolved = resolveUpstream(args.path)
            if (!resolved) return { errors: [{ message: `cannot resolve ${args.path} under ${root}` }] }
            return { path: resolved }
        })
        build.onResolve({ filter: /^\.\/context$/ }, (args) => {
            if (path.resolve(args.importer) === path.join(root, "plugin/render.tsx")) {
                return { path: slotProvider }
            }
        })
        build.onResolve(
            { filter: /^\.\.\/context\/(client|data|route|runtime|location|attention|storage|session-tabs|local)$/ },
            (args) => {
                const full = path.resolve(path.dirname(args.importer), args.path)
                for (const candidate of [full, `${full}.tsx`, `${full}.ts`]) {
                    if (stubs[candidate]) return { path: candidate, namespace: "stub" }
                }
            },
        )
        build.onLoad({ filter: /.*/, namespace: "stub" }, (args) => ({
            contents: stubs[args.path],
            loader: "ts",
        }))
    },
}

const result = await Bun.build({
    entrypoints: [entry],
    target: "bun",
    format: "esm",
    minify: true,
    plugins: [createSolidTransformPlugin(), plugin],
    jsx: { runtime: "automatic", importSource: "@opentui/solid" },
    external: [
        "solid-js",
        "solid-js/store",
        "solid-js/web",
        "@opentui/core",
        "@opentui/solid",
        "@opentui/keymap",
        "@opencode/plugin",
        "@opencode/plugin/tui",
        "@opencode/client",
        "@opencode/client/solid",
        "@opencode/schema",
        "@opencode/schema/vcs",
        "@opencode/theme",
        "@opencode/theme/tui",
        "@opencode/util",
        "@opencode/util/retry",
        "@opencode/util/flock",
        "effect",
        "remeda",
        "fuzzysort",
        "strip-ansi",
        "string-width",
        "get-east-asian-width",
        "@solid-primitives/event-bus",
        "node:fs",
        "node:path",
        "node:os",
        "node:url",
        "node:crypto",
    ],
})

if (!result.success) {
    for (const log of result.logs) console.error(log)
    process.exit(1)
}

const output = result.outputs.find((artifact) => artifact.path.endsWith(".js"))
if (!output) {
    console.error("build produced no JavaScript output")
    process.exit(1)
}
const text = await output.text()
fs.writeFileSync(path.join(here, "host.js"), `/* eslint-disable */\n${text}`)
console.log(`wrote host.js (${text.length + "/* eslint-disable */\n".length} bytes)`)
