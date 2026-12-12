import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, sep } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import { Linter } from "eslint"

// Boundary kind (R-0003): contract. These tests check the semantic behavior
// clients of the boundary guard rely on -- every source module is classified in
// the shared manifest, the two lists never overlap, and the lint rejects only
// real Node builtins and host packages rather than look-alike relative or
// scoped specifiers. The lint tests drive the exported production rule set
// through ESLint's public Linter interface instead of asserting selector text.

type BoundaryManifest = {
    pureCore: string[]
    adapters: string[]
}

const manifest = JSON.parse(
    readFileSync(new URL("../boundary-manifest.json", import.meta.url), "utf8"),
) as BoundaryManifest

// The config is loaded by URL so the test consumes the same rule set ESLint
// applies to pure core modules.
const boundaryConfigUrl = new URL("../eslint.config.js", import.meta.url).href
const { pureCoreBoundaryRules } = (await import(boundaryConfigUrl)) as {
    pureCoreBoundaryRules: Linter.RulesRecord
}

function collectSourceModules(directory: string): string[] {
    // Walk recursively so a module in a subdirectory cannot escape the
    // classification guard.
    return readdirSync(directory, { encoding: "utf8", recursive: true })
        .map((name) => name.replaceAll(sep, "/"))
        .filter((name) => name.endsWith(".ts") || name.endsWith(".tsx"))
        .sort()
}

function sourceModules(): string[] {
    const directory = fileURLToPath(new URL("../src/", import.meta.url))
    return collectSourceModules(directory).map((name) => `src/${name}`)
}

function verifyBoundarySpecifier(source: string): Linter.LintMessage[] {
    const linter = new Linter()
    return linter.verify(source, {
        languageOptions: { sourceType: "module" },
        rules: pureCoreBoundaryRules,
    })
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

test("the source walk covers modules in subdirectories", (t) => {
    // Arrange
    // Boundary kind: state-based unit test over a temporary directory fixture.
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-boundary-"))
    t.after(() => rmSync(directory, { recursive: true, force: true }))
    mkdirSync(join(directory, "nested"), { recursive: true })
    writeFileSync(join(directory, "top.ts"), "")
    writeFileSync(join(directory, "nested", "probe.tsx"), "")
    writeFileSync(join(directory, "nested", "notes.md"), "")

    // Act
    const modules = collectSourceModules(directory)

    // Assert
    assert.deepEqual(modules, ["nested/probe.tsx", "top.ts"])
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

test("a bare Node builtin import is rejected", () => {
    // Arrange
    const source = 'import { readFileSync } from "fs"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.equal(messages.length, 1)
    assert.equal(messages[0]?.ruleId, "no-restricted-syntax")
})

test("a node-prefixed builtin subpath import is rejected", () => {
    // Arrange
    const source = 'import { readFile } from "node:fs/promises"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.equal(messages.length, 1)
    assert.equal(messages[0]?.ruleId, "no-restricted-syntax")
})

test("re-exporting a Node builtin is rejected", () => {
    // Arrange
    const source = 'export * from "node:fs"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.equal(messages.length, 1)
    assert.equal(messages[0]?.ruleId, "no-restricted-syntax")
})

test("a relative import whose basename is a builtin is allowed", () => {
    // Arrange
    const source = 'import { read } from "./fs"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.deepEqual(messages, [])
})

test("a parent-relative import whose basename is a builtin is allowed", () => {
    // Arrange
    const source = 'import { join } from "../path"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.deepEqual(messages, [])
})

test("a scoped import whose basename is a builtin is allowed", () => {
    // Arrange
    const source = 'import { read } from "@scope/fs"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.deepEqual(messages, [])
})

test("a dynamic import of a relative builtin basename is allowed", () => {
    // Arrange
    const source = 'const module = await import("./fs")'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.deepEqual(messages, [])
})

test("a host package import is rejected", () => {
    // Arrange
    const source = 'import { Plugin } from "@opencode/plugin"'

    // Act
    const messages = verifyBoundarySpecifier(source)

    // Assert
    assert.equal(messages.length, 1)
    assert.equal(messages[0]?.ruleId, "no-restricted-syntax")
})
