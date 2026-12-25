import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import type { Plugin } from "vite"

const harnessDir = dirname(fileURLToPath(import.meta.url))
const pluginRoot = resolve(harnessDir, "../../..")
const hostShimPath = resolve(harnessDir, "../fixtures/solid-board-host.tsx")
const entryId = "virtual:solid-board-entry"
const resolvedEntryId = `\0${entryId}`

/** Layout modes accepted by the `/solid/` page (`?mode=`); the page defaults to the first. */
export const solidBoardModes = ["sidebar", "popup", "inbox"] as const

/**
 * Selectors the tag feature asserts on once the board renders tag chips and the
 * tag filter. The board has no tag UI yet, so this suite does not assert them.
 */
export const solidBoardTagSelectors = {
    chip: "[data-tag-chip]",
    filter: "[data-tag-filter]",
} as const

/** Narrow port that produces the browser script of the Solid board. */
export type SolidBoardBundler = () => Promise<string>

export type SolidBoardBundlerOptions = {
    /** Solid board module to host; defaults to the packaged GUI board source. */
    boardEntry?: string
}

/**
 * Default bundler adapter. It builds the Solid GUI board in memory with the
 * already installed Vite toolchain and replaces the host-only
 * `@opencode/plugin/gui` module with the small browser shim in
 * `fixtures/solid-board-host.tsx`. Nothing is written to disk.
 */
export function createSolidBoardBundler(options: SolidBoardBundlerOptions = {}): SolidBoardBundler {
    const boardEntry = options.boardEntry ?? resolve(pluginRoot, "src/gui.tsx")
    const entry: Plugin = {
        name: "solid-board-entry",
        resolveId: (id) => (id === entryId ? resolvedEntryId : undefined),
        load: (id) =>
            id === resolvedEntryId
                ? `import plugin from ${JSON.stringify(boardEntry)}\n` +
                  `import { mountBoard } from ${JSON.stringify(hostShimPath)}\n` +
                  "mountBoard(plugin)\n"
                : undefined,
    }
    return async () => {
        // Loaded on demand: the bundler toolchain only runs when the Solid board is served.
        const { build } = await import("vite")
        const { default: solid } = await import("vite-plugin-solid")
        const result = await build({
            root: pluginRoot,
            configFile: false,
            logLevel: "silent",
            plugins: [entry, solid()],
            resolve: { alias: { "@opencode/plugin/gui": hostShimPath } },
            define: { "process.env.NODE_ENV": '"production"' },
            build: {
                write: false,
                minify: false,
                rollupOptions: { input: entryId, output: { format: "iife", name: "FleetSolidBoard" } },
            },
        })
        const [chunk] = (result as { output: Array<{ code: string }> }).output
        return chunk.code
    }
}
