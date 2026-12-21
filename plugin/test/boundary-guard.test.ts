import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, posix, sep } from "node:path"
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

function collectSourceModules(directory: string, extensions: readonly string[] = [".ts", ".tsx"]): string[] {
    // Walk recursively so a module in a subdirectory cannot escape the
    // classification guard.
    return readdirSync(directory, { encoding: "utf8", recursive: true })
        .map((name) => name.replaceAll(sep, "/"))
        .filter((name) => extensions.some((extension) => name.endsWith(extension)))
        .sort()
}

function sourceModules(): string[] {
    const pluginRoot = fileURLToPath(new URL("../", import.meta.url))
    const source = collectSourceModules(join(pluginRoot, "src")).map((name) => `src/${name}`)
    const gui = collectSourceModules(join(pluginRoot, "gui"), [".js"]).map((name) => `gui/${name}`)
    return [...source, ...gui].sort()
}

function verifyBoundarySpecifier(source: string): Linter.LintMessage[] {
    const linter = new Linter()
    return linter.verify(source, {
        languageOptions: { sourceType: "module" },
        rules: pureCoreBoundaryRules,
    })
}

type SourceFile = { module: string; source: string }
type RuntimeCoupling = { module: string; specifier: string; resolved: string }

function runtimeImportSpecifiers(source: string): string[] {
    // Type-only imports name the port abstraction without importing runtime
    // behavior. Strip those declarations before walking runtime imports.
    const runtimeSource = source.replace(/\b(?:import|export)\s+type\b[\s\S]*?\bfrom\s*["'][^"']+["']/g, "")
    const specifiers: string[] = []
    for (const match of runtimeSource.matchAll(/\bfrom\s*["']([^"']+)["']/g)) {
        specifiers.push(match[1])
    }
    for (const match of runtimeSource.matchAll(/\bimport\s*\(\s*["']([^"']+)["']\s*\)/g)) {
        specifiers.push(match[1])
    }
    for (const match of runtimeSource.matchAll(/^\s*import\s+["']([^"']+)["']/gm)) {
        specifiers.push(match[1])
    }
    return specifiers
}

function resolveRuntimeImport(fromModule: string, specifier: string, pureCore: ReadonlySet<string>): string {
    const base = posix.normalize(posix.join(posix.dirname(fromModule), specifier))
    const candidates = [base]
    if (base.endsWith(".js")) {
        candidates.push(`${base.slice(0, -3)}.ts`, `${base.slice(0, -3)}.tsx`)
    } else {
        candidates.push(`${base}.ts`, `${base}.tsx`, `${base}.js`)
    }
    return candidates.find((candidate) => pureCore.has(candidate)) ?? base
}

function pureCoreRuntimeCoupling(files: readonly SourceFile[], pureCore: ReadonlySet<string>): RuntimeCoupling[] {
    return files.flatMap((file) => {
        if (!pureCore.has(file.module)) return []
        return runtimeImportSpecifiers(file.source).flatMap((specifier) => {
            if (!specifier.startsWith(".")) {
                return [{ module: file.module, specifier, resolved: specifier }]
            }
            const resolved = resolveRuntimeImport(file.module, specifier, pureCore)
            return pureCore.has(resolved) ? [] : [{ module: file.module, specifier, resolved }]
        })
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

// Boundary kind (R-0003): contract guardrail over packaged zero-build modules.
// The ESPree boundary rules catch ESM imports; these Psychoscript modules use
// CommonJS, so this guard also pins that pure-core GUI files cannot pull in
// host packages, Node builtins, ambient globals, or store/filesystem access.
test("pure-core Psychoscript modules contain no host, Node, or store access", () => {
    // Arrange
    const pluginRoot = fileURLToPath(new URL("../", import.meta.url))
    const pureCoreGui = manifest.pureCore.filter((module) => module.startsWith("gui/"))
    const forbidden =
        /\brequire\s*\(|^\s*(?:import|export)\b|\bglobalThis\b|\bprocess\b|\bfetch\s*\(|\bStore\b|\bsqlite\b|\bwriteFile\b/m

    // Act
    const violations = pureCoreGui.filter((module) => forbidden.test(readFileSync(join(pluginRoot, module), "utf8")))

    // Assert
    assert.ok(pureCoreGui.length > 0)
    assert.deepEqual(violations, [])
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

// Boundary kind (R-0003): contract guardrail for direct unowned coupling. A
// pure-core module may depend on another pure-core module or type-import a
// port, but runtime imports of adapters or unowned packages are forbidden.
test("pure-core runtime imports stay inside the pure-core boundary", () => {
    // Arrange
    const pluginRoot = fileURLToPath(new URL("../", import.meta.url))
    const pureCore = new Set(manifest.pureCore)
    const files = manifest.pureCore
        .filter((module) => module.startsWith("src/"))
        .map((module) => ({
            module,
            source: readFileSync(join(pluginRoot, module), "utf8"),
        }))

    // Act
    const violations = pureCoreRuntimeCoupling(files, pureCore)

    // Assert
    assert.deepEqual(violations, [])
})

// Boundary kind (R-0003): state-based unit negative probe proving the coupling
// guard rejects runtime adapter and unowned imports while allowing type-only
// port imports and pure-core collaborators.
test("the coupling guard rejects runtime adapter and unowned imports", () => {
    // Arrange
    const pureCore = new Set(["src/probe.ts", "src/reader.ts"])
    const files: SourceFile[] = [
        {
            module: "src/probe.ts",
            source: [
                'import { read } from "./reader.ts"',
                'import { write } from "./ports.ts"',
                'import type { Port } from "./ports.ts"',
                'import { client } from "unowned-sdk"',
            ].join("\n"),
        },
    ]

    // Act
    const violations = pureCoreRuntimeCoupling(files, pureCore)

    // Assert
    assert.deepEqual(violations, [
        { module: "src/probe.ts", specifier: "./ports.ts", resolved: "src/ports.ts" },
        { module: "src/probe.ts", specifier: "unowned-sdk", resolved: "unowned-sdk" },
    ])
})
