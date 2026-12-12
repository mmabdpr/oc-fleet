import assert from "node:assert/strict"
import { readFileSync, readdirSync } from "node:fs"
import test from "node:test"
import { fileURLToPath } from "node:url"

type BoundaryManifest = {
    pureCore: string[]
    adapters: string[]
}

const manifest = JSON.parse(
    readFileSync(new URL("../boundary-manifest.json", import.meta.url), "utf8"),
) as BoundaryManifest

function sourceModules(): string[] {
    const directory = fileURLToPath(new URL("../src/", import.meta.url))
    return readdirSync(directory)
        .filter((name) => name.endsWith(".ts") || name.endsWith(".tsx"))
        .map((name) => `src/${name}`)
        .sort()
}

test("every source module is classified as pure core or an adapter", () => {
    // Arrange
    const modules = sourceModules()
    const classified = [...manifest.pureCore, ...manifest.adapters]

    // Act
    const sortedClassified = classified.sort()

    // Assert
    assert.deepEqual(sortedClassified, modules)
})

test("the pure core and adapter lists are both non-empty", () => {
    // Arrange
    const pureCore = manifest.pureCore
    const adapters = manifest.adapters

    // Act
    const pureCoreIsPopulated = pureCore.length > 0
    const adaptersArePopulated = adapters.length > 0

    // Assert
    assert.equal(pureCoreIsPopulated, true)
    assert.equal(adaptersArePopulated, true)
})

test("a module is either pure core or an adapter, never both", () => {
    // Arrange
    const adapters = new Set(manifest.adapters)

    // Act
    const overlap = manifest.pureCore.filter((module) => adapters.has(module))

    // Assert
    assert.deepEqual(overlap, [])
})

test("the boundary lint consumes the shared manifest", () => {
    // Arrange
    const config = readFileSync(new URL("../eslint.config.js", import.meta.url), "utf8")

    // Act
    const usesManifest = /files:\s*boundaryManifest\.pureCore/.test(config)

    // Assert
    assert.equal(usesManifest, true)
})
