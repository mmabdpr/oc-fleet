import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { nodeFilesystem } from "../src/ports.ts"
import { loadPluginVersion, pluginVersion, withPluginVersion } from "../src/version.ts"
import { versionLabel } from "../src/version-label.ts"
import { memoryFilesystem } from "./contracts/filesystem.ts"

const pkg = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf8")) as {
    version: string
}

const missingVersion = "oc-fleet package metadata is missing a version: /tmp/pkg/package.json"

function captureError(run: () => void): unknown {
    try {
        run()
        return undefined
    } catch (error) {
        return error
    }
}

// Boundary kind (R-0003): thin true external-boundary integration test. It
// verifies the real adapter reads the package manifest the plugin ships with.
test("plugin version comes from the real package metadata", () => {
    // Arrange
    const filesystem = nodeFilesystem

    // Act
    const version = loadPluginVersion(filesystem)

    // Assert
    assert.equal(version, pkg.version)
    assert.match(version, /^\d+\.\d+\.\d+$/)
})

test("loadPluginVersion reads a manifest through the filesystem port", () => {
    // Arrange
    const source = new URL("file:///pkg/package.json")
    const memory = memoryFilesystem({ files: { [source.href]: '{"version":"1.2.3"}' } })

    // Act
    const version = loadPluginVersion(memory.filesystem, source)

    // Assert
    assert.equal(version, "1.2.3")
})

test("pluginVersion returns a valid version string", () => {
    // Arrange
    const source = new URL("file:///tmp/pkg/package.json")

    // Act
    const version = pluginVersion({ version: "1.2.3" }, source)

    // Assert
    assert.equal(version, "1.2.3")
})

test("pluginVersion rejects missing versions", () => {
    // Arrange
    const source = new URL("file:///tmp/pkg/package.json")

    // Act
    const error = captureError(() => pluginVersion({}, source))

    // Assert
    assert.ok(error instanceof Error)
    assert.equal(error.message, missingVersion)
})

test("pluginVersion rejects non-string versions", () => {
    // Arrange
    const source = new URL("file:///tmp/pkg/package.json")

    // Act
    const error = captureError(() => pluginVersion({ version: 3 }, source))

    // Assert
    assert.ok(error instanceof Error)
    assert.equal(error.message, missingVersion)
})

test("pluginVersion rejects blank versions", () => {
    // Arrange
    const source = new URL("file:///tmp/pkg/package.json")

    // Act
    const error = captureError(() => pluginVersion({ version: "   " }, source))

    // Assert
    assert.ok(error instanceof Error)
    assert.equal(error.message, missingVersion)
})

test("withPluginVersion preserves engine status and adds plugin metadata", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const status = {
        root,
        engine_version: "0.8.0",
        engine_protocol: 12,
    }

    // Act
    const result = withPluginVersion(status, "0.8.23")

    // Assert
    assert.equal(result.root, root)
    assert.equal(result.engine_version, "0.8.0")
    assert.equal(result.engine_protocol, 12)
    assert.equal(result.plugin_version, "0.8.23")
})

test("version label includes plugin, engine, and protocol", () => {
    // Arrange
    const status = {
        plugin_version: "0.8.0",
        engine_version: "0.8.0",
        engine_protocol: 12,
    }

    // Act
    const label = versionLabel(status)

    // Assert
    assert.equal(label, "plugin 0.8.0 · engine 0.8.0 · protocol 12")
})

test("version label renders compactly when plugin version is missing", () => {
    // Arrange
    const status = { engine_version: "0.8.0", engine_protocol: 12 }

    // Act
    const label = versionLabel(status)

    // Assert
    assert.equal(label, "plugin ? · engine 0.8.0 · protocol 12")
})
