import { readFile, writeFile } from "node:fs/promises"
import { dirname, resolve } from "node:path"
import { fileURLToPath, pathToFileURL } from "node:url"
import prettier from "prettier"
import { build } from "vite"

const scriptDir = dirname(fileURLToPath(import.meta.url))
const entryPath = resolve(scriptDir, "../src/psychoscript-settings.ts")
const defaultOutputPath = resolve(scriptDir, "../gui/settings.generated.js")

const header = `/* global module, exports */
// Generated from plugin/src/psychoscript-settings.ts by plugin/scripts/generate-psychoscript-settings.ts.
// Do not edit by hand; run \`npm run generate:gui\` in plugin/ to refresh.

`

async function bundleSettings(): Promise<string> {
    const result = await build({
        configFile: false,
        logLevel: "silent",
        build: {
            write: false,
            minify: false,
            target: "es2022",
            lib: {
                entry: entryPath,
                formats: ["cjs"],
                fileName: () => "settings.generated.js",
            },
            rollupOptions: { output: { exports: "named", inlineDynamicImports: true } },
        },
    })
    const outputs = Array.isArray(result) ? result : [result]
    const chunks: string[] = []
    for (const output of outputs) {
        if (!("output" in output)) continue
        for (const item of output.output) {
            if (item.type === "chunk") chunks.push(item.code)
        }
    }
    const code = chunks.join("\n").replace(/\r\n/g, "\n").trimEnd()
    if (code.length === 0) throw new Error("Vite did not emit the Settings bundle")
    const config = await prettier.resolveConfig(defaultOutputPath, { editorconfig: true })
    return prettier.format(`${header}${code}\nmodule.exports = exports\n`, { ...config, parser: "babel" })
}

/** Render the deterministic self-contained CommonJS Settings module. */
export async function renderPsychoscriptSettings(): Promise<string> {
    return await bundleSettings()
}

/** Write the generated CommonJS Settings module. */
export async function generatePsychoscriptSettings(outputPath = defaultOutputPath): Promise<string> {
    const source = await renderPsychoscriptSettings()
    await writeFile(outputPath, source)
    return source
}

/** Verify the checked-in copy matches the generator byte-for-byte without rewriting it. */
export async function checkPsychoscriptSettings(outputPath = defaultOutputPath): Promise<void> {
    const expected = await renderPsychoscriptSettings()
    let actual: string
    try {
        actual = await readFile(outputPath, "utf8")
    } catch {
        throw new Error(`missing ${outputPath}; run npm run generate:gui in plugin/`)
    }
    if (actual !== expected) throw new Error(`${outputPath} is out of date; run npm run generate:gui in plugin/`)
}

const invokedPath = process.argv[1] ? pathToFileURL(resolve(process.argv[1])).href : ""
if (import.meta.url === invokedPath) {
    if (process.argv.includes("--check")) {
        try {
            await checkPsychoscriptSettings()
            console.log("settings.generated.js is up to date")
        } catch (error) {
            console.error(error instanceof Error ? error.message : String(error))
            process.exitCode = 1
        }
    } else {
        await generatePsychoscriptSettings()
        console.log("generated plugin/gui/settings.generated.js")
    }
}
