/* global process, console */
import { spawnSync } from "node:child_process"
import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"

const pluginRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..")
const update = process.argv.slice(2).includes("--update")
const env = { ...process.env }
if (update) {
    env.VISUAL_UPDATE = "1"
} else {
    delete env.VISUAL_UPDATE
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
