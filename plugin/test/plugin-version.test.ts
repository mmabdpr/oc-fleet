import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { PLUGIN_VERSION, pluginVersion, withPluginVersion } from "../src/version.ts"
import { versionLabel } from "../src/version-label.ts"

const pkg = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf8")) as {
    version: string
}

test("plugin version comes from package metadata", () => {
    assert.equal(PLUGIN_VERSION, pkg.version)
    assert.match(PLUGIN_VERSION, /^\d+\.\d+\.\d+$/)
})

test("pluginVersion rejects missing, non-string, and blank versions", () => {
    const source = new URL("file:///tmp/pkg/package.json")
    assert.equal(pluginVersion({ version: "1.2.3" }, source), "1.2.3")
    for (const metadata of [{}, { version: 3 }, { version: "   " }, { version: undefined }]) {
        assert.throws(
            () => pluginVersion(metadata, source),
            (error: unknown) =>
                error instanceof Error &&
                error.message === "oc-fleet package metadata is missing a version: /tmp/pkg/package.json",
        )
    }
})

test("withPluginVersion preserves engine status and adds plugin metadata", () => {
    const root = "/workspace/sample-project"
    const status = withPluginVersion({
        root,
        engine_version: "0.8.0",
        engine_protocol: 12,
    })

    assert.equal(status.root, root)
    assert.equal(status.engine_version, "0.8.0")
    assert.equal(status.engine_protocol, 12)
    assert.equal(status.plugin_version, PLUGIN_VERSION)
})

test("version label includes plugin, engine, and protocol", () => {
    assert.equal(
        versionLabel({
            plugin_version: "0.8.0",
            engine_version: "0.8.0",
            engine_protocol: 12,
        }),
        "plugin 0.8.0 · engine 0.8.0 · protocol 12",
    )
})

test("version label renders compactly when plugin version is missing", () => {
    assert.equal(
        versionLabel({ engine_version: "0.8.0", engine_protocol: 12 }),
        "plugin ? · engine 0.8.0 · protocol 12",
    )
})
