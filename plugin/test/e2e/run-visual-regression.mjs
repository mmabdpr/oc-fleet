/* global process, console */
import { spawnSync } from "node:child_process"
import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const pluginRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..")
const args = process.argv.slice(2)
let update = false
let reviewNote = process.env.VISUAL_REVIEW_NOTE ?? ""
for (let index = 0; index < args.length; index += 1) {
    const arg = args[index]
    if (arg === "--update") {
        update = true
    } else if (arg === "--review-note") {
        const value = args[index + 1]
        if (!value || value.startsWith("--")) {
            console.error("visual-regression: --review-note requires a non-empty review note value")
            process.exit(1)
        }
        reviewNote = value
        index += 1
    } else {
        console.error(`visual-regression: unknown argument: ${arg}`)
        process.exit(1)
    }
}
if (update && reviewNote.trim().length < 12) {
    console.error(
        'visual-regression: --update requires --review-note "<what was reviewed>" with at least 12 characters',
    )
    process.exit(1)
}
const env = { ...process.env }
if (update) {
    env.VISUAL_UPDATE = "1"
    env.VISUAL_REVIEW_NOTE = reviewNote.trim()
} else {
    delete env.VISUAL_UPDATE
    delete env.VISUAL_REVIEW_NOTE
}

const result = spawnSync(
    process.execPath,
    [
        "node_modules/vitest/vitest.mjs",
        "run",
        "test/e2e/visual-regression.test.tsx",
        "test/e2e/visual-harness.test.tsx",
    ],
    { cwd: pluginRoot, env, stdio: "inherit" },
)
if (result.error) {
    console.error(`visual-regression: ${result.error.message}`)
    process.exit(1)
}
if (result.signal) {
    process.kill(process.pid, result.signal)
}
process.exit(result.status ?? 1)
