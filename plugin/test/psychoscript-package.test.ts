import assert from "node:assert/strict"
import { existsSync, lstatSync, readFileSync, readdirSync } from "node:fs"
import { createRequire } from "node:module"
import { join, relative, resolve, sep } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import vm from "node:vm"

// Boundary kind (R-0003): contract tests for the packaged Psychoscript plugin
// and its exports. They assert the semantic packaging contract clients and the
// Desktop host rely on: ./gui-experimental resolves plugin/gui/plugin.toml,
// plugin.toml matches the package and Psychoscript contract, and every GUI file
// is zero-build CommonJS source packaged inside the folder.

const pluginRoot = fileURLToPath(new URL("../", import.meta.url))
const guiRoot = join(pluginRoot, "gui")
const manifestPath = join(pluginRoot, "boundary-manifest.json")
const packageJsonPath = join(pluginRoot, "package.json")

type PackageJson = {
    name: string
    version: string
    exports: Record<string, string>
    files: string[]
}
type BoundaryManifest = { pureCore: string[]; adapters: string[] }

function readPackageJson(): PackageJson {
    return JSON.parse(readFileSync(packageJsonPath, "utf8")) as PackageJson
}

function parseSimpleToml(source: string): Record<string, unknown> {
    const values: Record<string, unknown> = {}
    for (const line of source.split(/\r?\n/)) {
        const trimmed = line.trim()
        if (trimmed.length === 0 || trimmed.startsWith("#")) continue
        const match = /^([a-z_]+)\s*=\s*(.+)$/.exec(trimmed)
        if (!match) throw new Error(`unsupported plugin.toml line: ${line}`)
        const raw = match[2] ?? ""
        values[match[1] ?? ""] = JSON.parse(raw)
    }
    return values
}

function guiFiles(): string[] {
    return readdirSync(guiRoot, { encoding: "utf8", withFileTypes: true })
        .filter((entry) => entry.isFile())
        .map((entry) => entry.name)
        .sort()
}

test("package export ./gui-experimental resolves to plugin/gui/plugin.toml", () => {
    // Arrange
    const requireFromPlugin = createRequire(join(pluginRoot, "package.json"))
    const expected = join(guiRoot, "plugin.toml")

    // Act
    const resolved = requireFromPlugin.resolve("oc-fleet/gui-experimental")

    // Assert
    assert.equal(resolve(resolved), expected)
    assert.equal(existsSync(resolved), true)
})

test("package metadata exports the Psychoscript manifest and packages the gui folder", () => {
    // Arrange
    const metadata = readPackageJson()

    // Act
    const guiExport = metadata.exports["./gui-experimental"]

    // Assert
    assert.equal(guiExport, "./gui/plugin.toml")
    assert.equal(guiExport?.endsWith(".cjs"), false)
    assert.ok(metadata.files.includes("gui"))
    assert.ok(metadata.files.includes("src"))
})

test("plugin.toml matches the package identity and declares the Psychoscript contract", () => {
    // Arrange
    const metadata = readPackageJson()
    const toml = parseSimpleToml(readFileSync(join(guiRoot, "plugin.toml"), "utf8"))

    // Act
    const entryPath = join(guiRoot, "init.js")

    // Assert
    assert.deepEqual(Object.keys(toml).sort(), [
        "capabilities",
        "contract",
        "description",
        "entry",
        "id",
        "name",
        "version",
    ])
    assert.equal(toml.id, "oc-fleet")
    assert.match(String(toml.id), /^[a-z][a-z0-9-]{0,63}$/)
    assert.equal(typeof toml.name, "string")
    assert.ok(String(toml.name).length > 0)
    assert.equal(toml.version, metadata.version)
    assert.match(String(toml.version), /^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$/)
    assert.equal(toml.contract, "1.21")
    assert.match(String(toml.contract), /^\d+\.\d+$/)
    assert.equal(typeof toml.description, "string")
    assert.equal(toml.entry, "init.js")
    assert.match(String(toml.entry), /^[A-Za-z0-9_./-]+\.js$/)
    assert.deepEqual(toml.capabilities, ["server-write"])
    assert.equal(existsSync(entryPath), true)
})

test("the plugin folder contains only plugin.toml and plain developer JS modules", () => {
    // Arrange
    const entries = readdirSync(guiRoot, { withFileTypes: true })
    const plainFiles = entries.every(
        (entry) => entry.isFile() && !lstatSync(join(guiRoot, entry.name)).isSymbolicLink(),
    )
    const names = entries.map((entry) => entry.name).sort()

    // Act
    const disallowed = names.filter((name) => name !== "plugin.toml" && !name.endsWith(".js"))

    // Assert
    assert.equal(plainFiles, true)
    assert.deepEqual(disallowed, [])
    assert.deepEqual(names, ["bridge.js", "host.js", "init.js", "plugin.toml", "shell.js"])
})

test("every Psychoscript module is valid zero-build CommonJS source", () => {
    // Arrange
    const modules = guiFiles().filter((name) => name.endsWith(".js"))
    const problems: string[] = []
    for (const name of modules) {
        const source = readFileSync(join(guiRoot, name), "utf8")
        if (!source.includes("module.exports")) problems.push(`${name}: missing module.exports`)
        if (/^\s*(?:import|export)\b/m.test(source)) problems.push(`${name}: ESM syntax`)
        try {
            vm.compileFunction(source, ["exports", "require", "module", "__filename", "__dirname"], { filename: name })
        } catch (error) {
            problems.push(`${name}: ${error instanceof Error ? error.message : String(error)}`)
        }
    }

    // Act
    const zeroBuild = modules.length > 0 && problems.length === 0

    // Assert
    assert.equal(zeroBuild, true, problems.join("; "))
})

test("Psychoscript modules require only host packages or local packaged modules", () => {
    // Arrange
    const modules = guiFiles().filter((name) => name.endsWith(".js"))
    const problems: string[] = []
    for (const name of modules) {
        const source = readFileSync(join(guiRoot, name), "utf8")
        for (const match of source.matchAll(/require\(\s*["']([^"']+)["']\s*\)/g)) {
            const specifier = match[1] ?? ""
            if (specifier === "@opencode/plugin" || specifier === "@opencode/ui") continue
            if (!specifier.startsWith("./")) {
                problems.push(`${name}: unexpected require "${specifier}"`)
                continue
            }
            const target = resolve(guiRoot, specifier.endsWith(".js") ? specifier : `${specifier}.js`)
            if (relative(guiRoot, target).startsWith("..") || !existsSync(target)) {
                problems.push(`${name}: unresolved local require "${specifier}"`)
            }
        }
    }

    // Act
    const packagedOnly = modules.length > 0 && problems.length === 0

    // Assert
    assert.equal(packagedOnly, true, problems.join("; "))
})

test("the boundary manifest classifies every Psychoscript module exactly once", () => {
    // Arrange
    const manifest = JSON.parse(readFileSync(manifestPath, "utf8")) as BoundaryManifest
    const modules = guiFiles()
        .filter((name) => name.endsWith(".js"))
        .map((name) => `gui/${name}`)
        .sort()
    const classified = [...manifest.pureCore, ...manifest.adapters].filter((name) => name.startsWith("gui/")).sort()

    // Act
    const overlap = manifest.pureCore.filter((name) => manifest.adapters.includes(name))

    // Assert
    assert.deepEqual(classified, modules)
    assert.deepEqual(overlap, [])
    assert.deepEqual(manifest.pureCore.filter((name) => name.startsWith("gui/")).sort(), [
        "gui/bridge.js",
        "gui/shell.js",
    ])
    assert.deepEqual(manifest.adapters.filter((name) => name.startsWith("gui/")).sort(), ["gui/host.js", "gui/init.js"])
})

test("the packaged plugin does not depend on paths outside its folder", () => {
    // Arrange
    const modules = guiFiles().filter((name) => name.endsWith(".js"))
    const absolutePathPattern = /(?:^|["'`\s])(?:\/(?:Users|home|private|tmp)\/|[A-Za-z]:\\)/m

    // Act
    const leaks = modules.filter((name) => absolutePathPattern.test(readFileSync(join(guiRoot, name), "utf8")))

    // Assert
    assert.deepEqual(leaks, [])
    assert.equal(relative(pluginRoot, guiRoot).split(sep).join("/"), "gui")
})
