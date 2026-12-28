import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import {
    cpSync,
    existsSync,
    lstatSync,
    mkdirSync,
    mkdtempSync,
    readFileSync,
    readdirSync,
    realpathSync,
    rmSync,
    writeFileSync,
} from "node:fs"
import { createRequire } from "node:module"
import { tmpdir } from "node:os"
import { join, relative, resolve, sep } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import vm from "node:vm"
import { checkPsychoscriptSettings, renderPsychoscriptSettings } from "../scripts/generate-psychoscript-settings.ts"
import { parsePluginManifest, resolvePluginGui } from "./e2e/harness/plugin-host-server.ts"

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
    scripts?: Record<string, string>
}
type BoundaryManifest = { pureCore: string[]; adapters: string[] }

function readPackageJson(): PackageJson {
    return JSON.parse(readFileSync(packageJsonPath, "utf8")) as PackageJson
}

function guiFiles(): string[] {
    return readdirSync(guiRoot, { encoding: "utf8", withFileTypes: true })
        .filter((entry) => entry.isFile())
        .map((entry) => entry.name)
        .sort()
}

test("package smoke test resolves the one GUI export and manifest entry through the shared harness resolver", async () => {
    // Arrange
    const expectedManifest = join(guiRoot, "plugin.toml")

    // Act
    const gui = await resolvePluginGui(pluginRoot)

    // Assert
    assert.equal(resolve(gui.manifestPath), expectedManifest)
    assert.equal(resolve(gui.guiDir), guiRoot)
    assert.equal(existsSync(gui.manifestPath), true)
    assert.equal(gui.entryPath, join(guiRoot, gui.entry))
    assert.ok(gui.modules.includes(gui.entry))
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
    assert.ok(metadata.files.includes("boundary-manifest.json"))
    assert.equal(metadata.files.includes("dist"), false)
})

test("package metadata retires the duplicate GUI build and exposes one GUI export", () => {
    // Arrange
    const metadata = readPackageJson()
    const scripts = metadata.scripts ?? {}

    // Act
    const guiExports = Object.entries(metadata.exports)
        .filter(([key, value]) => key.toLowerCase().includes("gui") || value.toLowerCase().includes("gui"))
        .sort(([left], [right]) => left.localeCompare(right))
    const duplicateBuilds = Object.entries(scripts)
        .filter(([, command]) => /\bvite\s+build\b|\bdist\//.test(command))
        .map(([name]) => name)
    const retiredBuild = {
        duplicateBuilds,
        distPackaged: metadata.files.includes("dist"),
    }

    // Assert
    assert.deepEqual(guiExports, [["./gui-experimental", "./gui/plugin.toml"]])
    assert.deepEqual(retiredBuild, { duplicateBuilds: [], distPackaged: false })
})

test("Settings generator scripts check the checked-in module without building a duplicate bundle", () => {
    // Arrange
    const scripts = readPackageJson().scripts ?? {}

    // Act
    const generate = scripts["generate:gui"] ?? ""
    const check = scripts["build:gui"] ?? ""

    // Assert
    assert.match(generate, /scripts\/generate-psychoscript-settings\.ts$/)
    assert.match(check, /scripts\/generate-psychoscript-settings\.ts --check$/)
    assert.equal(/\bvite\b/.test(check), false)
})

test("the plugin source tree contains no retired desktop GUI implementation or bundle", () => {
    // Arrange
    const srcEntries = readdirSync(join(pluginRoot, "src"), { encoding: "utf8" })

    // Act
    const retiredSources = srcEntries.filter((name) => /^gui(?:[.-]|$)/.test(name)).sort()
    const staleBuild = {
        viteConfig: existsSync(join(pluginRoot, "vite.config.ts")),
        dist: existsSync(join(pluginRoot, "dist")),
    }

    // Assert
    assert.deepEqual(retiredSources, [])
    assert.deepEqual(staleBuild, { viteConfig: false, dist: false })
})

// Boundary kind (R-0003): true external-boundary integration for the installer
// upgrade contract. Seeds an isolated home with a retired GUI bundle, runs the
// real installer once on POSIX, and checks the installed package is replaced as
// a unit so the obsolete bundle disappears and the current export resolves.
test(
    "install.sh replaces a seeded installed package and removes the retired GUI bundle",
    { skip: process.platform === "win32" },
    async (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        mkdirSync(join(fixture.installedPlugin, "dist"), { recursive: true })
        writeFileSync(join(fixture.installedPlugin, "dist", "gui-experimental.cjs"), "module.exports = {}\n")
        writeFileSync(join(fixture.installedPlugin, "stale-install-marker.txt"), "old install\n")

        // Act
        const result = runInstallScript(fixture)

        // Assert
        assert.equal(result.status, 0, result.stderr)
        assert.equal(existsSync(join(fixture.installedPlugin, "dist")), false)
        assert.equal(existsSync(join(fixture.installedPlugin, "dist", "gui-experimental.cjs")), false)
        assert.equal(existsSync(join(fixture.installedPlugin, "stale-install-marker.txt")), false)
        const installedGui = join(fixture.installedPlugin, "gui")
        const gui = await resolvePluginGui(fixture.installedPlugin)
        assert.equal(realpathSync(gui.manifestPath), realpathSync(join(installedGui, "plugin.toml")))
        assert.equal(realpathSync(gui.entryPath), realpathSync(join(installedGui, gui.entry)))
        assert.deepEqual(
            gui.modules,
            readdirSync(guiRoot, { encoding: "utf8" })
                .filter((name) => name.endsWith(".js"))
                .sort(),
        )
        assert.equal(existsSync(join(fixture.installedPlugin, "dist")), false)
        const releasePlugin = join(fixture.repository, "artifacts", "releases", `oc-fleet-${fixture.version}`, "plugin")
        assert.equal(existsSync(join(releasePlugin, "dist")), false)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)

test("plugin.toml matches the package identity and declares the Psychoscript contract", () => {
    // Arrange
    const metadata = readPackageJson()
    const toml = parsePluginManifest(readFileSync(join(guiRoot, "plugin.toml"), "utf8"), join(guiRoot, "plugin.toml"))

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
    assert.deepEqual(names, [
        "board-controller.js",
        "board-model.js",
        "bridge.js",
        "host.js",
        "init.js",
        "plugin.toml",
        "settings.generated.js",
        "shell.js",
        "view.js",
    ])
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

test("the packaged Settings CommonJS module exports the shared workflow and restart mapper", () => {
    // Arrange
    const source = readFileSync(join(guiRoot, "settings.generated.js"), "utf8")
    const generatedModule = { exports: {} as Record<string, unknown> }
    const load = vm.compileFunction(source, ["exports", "require", "module"], {
        filename: "settings.generated.js",
    })
    const unexpectedRequire = (specifier: string): never => {
        throw new Error(`generated Settings module required ${specifier}`)
    }

    // Act
    load(generatedModule.exports, unexpectedRequire, generatedModule)

    // Assert
    assert.equal(typeof generatedModule.exports.runPsychoscriptSettings, "function")
    assert.equal(typeof generatedModule.exports.settingsMenu, "function")
    assert.equal(typeof generatedModule.exports.loopRestartToast, "function")
})

test("the checked-in Settings CommonJS module matches the TypeScript generator byte-for-byte", async () => {
    // Arrange
    const outputPath = join(guiRoot, "settings.generated.js")
    const checkedIn = readFileSync(outputPath, "utf8")

    // Act
    const rendered = await renderPsychoscriptSettings()

    // Assert
    assert.equal(checkedIn, rendered)
})

test("the generator parity check rejects a stale copy without rewriting it", async () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-settings-parity-"))
    const stale = join(directory, "settings.generated.js")
    writeFileSync(stale, "stale generated copy\n")
    try {
        // Act
        const error = await checkPsychoscriptSettings(stale).then(
            () => undefined,
            (reason: unknown) => reason,
        )

        // Assert
        assert.ok(error instanceof Error)
        assert.match(error.message, /out of date/)
        assert.equal(readFileSync(stale, "utf8"), "stale generated copy\n")
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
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
        "gui/settings.generated.js",
        "gui/shell.js",
    ])
    assert.deepEqual(manifest.adapters.filter((name) => name.startsWith("gui/")).sort(), [
        "gui/board-controller.js",
        "gui/board-model.js",
        "gui/host.js",
        "gui/init.js",
        "gui/view.js",
    ])
})

test("the boundary manifest classifies only modules packaged with the plugin", () => {
    // Arrange
    const manifest = JSON.parse(readFileSync(manifestPath, "utf8")) as BoundaryManifest
    const entries = [...manifest.pureCore, ...manifest.adapters]

    // Act
    const problems = entries.flatMap((entry, index) => {
        const issues: string[] = []
        if (!existsSync(join(pluginRoot, entry))) issues.push(`${entry}: missing`)
        if (entries.indexOf(entry) !== index) issues.push(`${entry}: duplicate`)
        return issues
    })

    // Assert
    assert.deepEqual(problems, [])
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

type InstallFixture = {
    repository: string
    home: string
    installedPlugin: string
    version: string
    env: NodeJS.ProcessEnv
}

function createInstallFixture(includeBoundaryManifest: boolean): InstallFixture {
    const repository = mkdtempSync(join(tmpdir(), "oc-fleet-install-repo-"))
    const home = mkdtempSync(join(tmpdir(), "oc-fleet-install-home-"))
    const fakeTools = join(home, "fake-tools.sh")
    mkdirSync(join(repository, "plugin"), { recursive: true })
    mkdirSync(join(repository, "agents"), { recursive: true })
    cpSync(resolve(pluginRoot, "..", "install.sh"), join(repository, "install.sh"))
    cpSync(join(pluginRoot, "package.json"), join(repository, "plugin", "package.json"))
    cpSync(join(pluginRoot, "package-lock.json"), join(repository, "plugin", "package-lock.json"))
    cpSync(join(pluginRoot, "src"), join(repository, "plugin", "src"), { recursive: true })
    cpSync(guiRoot, join(repository, "plugin", "gui"), { recursive: true })
    if (includeBoundaryManifest) {
        cpSync(manifestPath, join(repository, "plugin", "boundary-manifest.json"))
    }
    cpSync(resolve(pluginRoot, "..", "agents"), join(repository, "agents"), { recursive: true })
    cpSync(resolve(pluginRoot, "..", "skills"), join(repository, "skills"), { recursive: true })
    writeFileSync(fakeTools, ["dotnet() { return 0; }", "npm() { return 0; }", ""].join("\n"))
    const env = {
        ...process.env,
        HOME: home,
        XDG_CONFIG_HOME: "",
        OPENCODE_CONFIG_DIR: "",
        FLEET_BIN_DIR: join(home, "bin"),
        BASH_ENV: fakeTools,
    }
    return {
        repository,
        home,
        installedPlugin: join(home, ".config", "opencode", "plugins", "oc-fleet"),
        version: readPackageJson().version,
        env,
    }
}

function cleanupInstallFixture(fixture: InstallFixture): void {
    rmSync(fixture.repository, { recursive: true, force: true })
    rmSync(fixture.home, { recursive: true, force: true })
}

function runInstallScript(fixture: InstallFixture, args: string[] = []) {
    return spawnSync("/bin/bash", ["install.sh", ...args], {
        cwd: fixture.repository,
        env: fixture.env,
        encoding: "utf8",
        timeout: 60_000,
    })
}

function installCleanRelease(fixture: InstallFixture): void {
    const result = runInstallScript(fixture)
    if (result.status !== 0) {
        throw new Error(`install.sh failed: ${result.stderr}`)
    }
}

function snapshotTree(root: string): string[] {
    const entries: string[] = []
    const walk = (directory: string): void => {
        for (const entry of readdirSync(directory, { withFileTypes: true })) {
            const full = join(directory, entry.name)
            const stats = lstatSync(full)
            const kind = entry.isDirectory() ? "dir" : entry.isSymbolicLink() ? "link" : "file"
            entries.push(`${relative(root, full).split(sep).join("/")} ${kind} ${stats.mtimeMs} ${stats.size}`)
            if (entry.isDirectory()) walk(full)
        }
    }
    walk(root)
    return entries.sort()
}

function stagingDirectories(root: string): string[] {
    if (!existsSync(root)) return []
    return readdirSync(root, { withFileTypes: true }).flatMap((entry) => {
        const full = join(root, entry.name)
        const nested = entry.isDirectory() ? stagingDirectories(full) : []
        return entry.name.startsWith(".oc-fleet-") ? [full, ...nested] : nested
    })
}

// Boundary kind (R-0003): true external-boundary integration for the installer
// packaging contract. Runs the real install.sh in an isolated temporary
// repository and home with BASH_ENV function stubs for dotnet and npm, then
// checks the packaged release and installed package ship the Psychoscript
// manifest, zero-build GUI modules, and boundary manifest and resolve their own
// export.
test("install.sh packages and installs the Psychoscript GUI release", { skip: process.platform === "win32" }, (t) => {
    // Arrange
    const fixture = createInstallFixture(true)
    t.after(() => cleanupInstallFixture(fixture))

    // Act
    const result = runInstallScript(fixture)

    // Assert
    assert.equal(result.status, 0, result.stderr)
    const installedGui = join(fixture.installedPlugin, "gui")
    assert.equal(existsSync(join(installedGui, "plugin.toml")), true)
    assert.equal(existsSync(join(installedGui, "init.js")), true)
    assert.equal(existsSync(join(fixture.installedPlugin, "boundary-manifest.json")), true)
    const expectedGuiFiles = readdirSync(guiRoot, { encoding: "utf8" }).sort()
    assert.deepEqual(readdirSync(installedGui, { encoding: "utf8" }).sort(), expectedGuiFiles)
    for (const name of expectedGuiFiles) {
        assert.equal(
            readFileSync(join(installedGui, name), "utf8"),
            readFileSync(join(guiRoot, name), "utf8"),
            `installed gui/${name} differs from the packaged source`,
        )
    }
    assert.equal(
        readFileSync(join(fixture.installedPlugin, "boundary-manifest.json"), "utf8"),
        readFileSync(manifestPath, "utf8"),
    )
    const metadata = JSON.parse(readFileSync(join(fixture.installedPlugin, "package.json"), "utf8")) as PackageJson
    const resolved = createRequire(join(fixture.installedPlugin, "package.json")).resolve(
        `${metadata.name}/gui-experimental`,
    )
    assert.equal(realpathSync(resolved), realpathSync(join(installedGui, "plugin.toml")))
    assert.equal(existsSync(join(fixture.installedPlugin, "dist")), false)
    const releaseRoot = join(fixture.repository, "artifacts", "releases")
    const releasePlugin = join(releaseRoot, `oc-fleet-${fixture.version}`, "plugin")
    assert.equal(existsSync(join(releasePlugin, "gui", "plugin.toml")), true)
    assert.equal(existsSync(join(releasePlugin, "gui", "init.js")), true)
    assert.equal(existsSync(join(releasePlugin, "boundary-manifest.json")), true)
    assert.equal(existsSync(join(releasePlugin, "dist")), false)
    for (const id of ["fleet-testing", "fleet-cqrs", "fleet-ui-design"]) {
        const installedSkill = join(fixture.home, ".local", "share", "oc-fleet", "skills", id, "SKILL.md")
        assert.equal(existsSync(installedSkill), true, `install.sh did not install ${id}`)
        assert.equal(
            readFileSync(installedSkill, "utf8"),
            readFileSync(resolve(pluginRoot, "..", "skills", id, "SKILL.md"), "utf8"),
        )
        const skillLink = join(fixture.home, ".config", "opencode", "skills", id, "SKILL.md")
        assert.equal(lstatSync(skillLink).isSymbolicLink(), true, `install.sh did not link ${id}`)
        assert.equal(realpathSync(skillLink), realpathSync(installedSkill))
    }
    const releaseArchive = join(releaseRoot, `oc-fleet-${fixture.version}.tar.gz`)
    assert.equal(existsSync(releaseArchive), true)
    const listing = spawnSync("tar", ["-tzf", releaseArchive], { encoding: "utf8" })
    assert.equal(listing.status, 0, listing.stderr)
    const archiveEntries = listing.stdout.split(/\r?\n/).filter((entry) => entry.length > 0)
    const archivePrefix = `oc-fleet-${fixture.version}/`
    for (const required of ["RELEASE.json", "plugin/", "engine/", "agents/", "skills/"]) {
        assert.ok(
            archiveEntries.includes(`${archivePrefix}${required}`),
            `release archive is missing ${required}: ${listing.stdout}`,
        )
    }
    const unexpectedMetadata = archiveEntries.filter((entry) =>
        entry.split("/").some((part) => part.startsWith("._") || /xattr/i.test(part)),
    )
    assert.deepEqual(unexpectedMetadata, [])
})

test("install.sh rejects a package missing the boundary manifest", { skip: process.platform === "win32" }, (t) => {
    // Arrange
    const fixture = createInstallFixture(false)
    t.after(() => cleanupInstallFixture(fixture))

    // Act
    const result = runInstallScript(fixture)

    // Assert
    assert.notEqual(result.status, 0)
    assert.match(result.stderr, /boundary-manifest\.json/)
    assert.equal(existsSync(fixture.installedPlugin), false)
})

// Boundary kind (R-0003): true external-boundary integration for the installer
// verification contract. Runs the real install.sh --verify against an isolated
// install fixture and checks exit codes, output, and the read-only invariant.

test(
    "install.sh --verify succeeds on a clean install without modifying installed files",
    { skip: process.platform === "win32" },
    (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        installCleanRelease(fixture)
        const before = snapshotTree(fixture.home)

        // Act
        const result = runInstallScript(fixture, ["--verify"])

        // Assert
        assert.equal(result.status, 0, result.stderr)
        assert.ok(result.stdout.includes(`installed oc-fleet ${fixture.version} matches this checkout`))
        assert.match(result.stdout, /artifacts\/engine is absent; skipped installed engine comparison/)
        assert.deepEqual(snapshotTree(fixture.home), before)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)

test(
    "install.sh --verify fails with a reinstall hint when an installed GUI file is stale",
    { skip: process.platform === "win32" },
    (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        installCleanRelease(fixture)
        const staleFile = join(fixture.installedPlugin, "gui", "view.js")
        writeFileSync(staleFile, `${readFileSync(staleFile, "utf8")}\n// stale\n`)
        const before = snapshotTree(fixture.home)

        // Act
        const result = runInstallScript(fixture, ["--verify"])

        // Assert
        assert.notEqual(result.status, 0)
        assert.match(
            result.stderr,
            /installed plugin gui does not match this checkout; run \.\/install\.sh to reinstall/,
        )
        assert.deepEqual(snapshotTree(fixture.home), before)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)

test(
    "install.sh --verify fails with a reinstall hint when the installed release archive is missing",
    { skip: process.platform === "win32" },
    (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        installCleanRelease(fixture)
        const archive = join(
            fixture.home,
            ".local",
            "share",
            "oc-fleet",
            "releases",
            `oc-fleet-${fixture.version}.tar.gz`,
        )
        rmSync(archive)
        const before = snapshotTree(fixture.home)

        // Act
        const result = runInstallScript(fixture, ["--verify"])

        // Assert
        assert.notEqual(result.status, 0)
        assert.match(result.stderr, /installed release archive is missing/)
        assert.match(result.stderr, /run \.\/install\.sh to reinstall/)
        assert.deepEqual(snapshotTree(fixture.home), before)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)

test(
    "install.sh --verify emits a reinstall hint when the installed GUI package is incomplete",
    { skip: process.platform === "win32" },
    (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        installCleanRelease(fixture)
        rmSync(join(fixture.installedPlugin, "gui", "plugin.toml"))
        const before = snapshotTree(fixture.home)

        // Act
        const result = runInstallScript(fixture, ["--verify"])

        // Assert
        assert.notEqual(result.status, 0)
        assert.match(result.stderr, /missing gui\/plugin\.toml/)
        assert.match(result.stderr, /run \.\/install\.sh to reinstall/)
        assert.deepEqual(snapshotTree(fixture.home), before)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)

test(
    "install.sh --verify rejects unexpected top-level entries in the installed plugin package",
    { skip: process.platform === "win32" },
    (t) => {
        // Arrange
        const fixture = createInstallFixture(true)
        t.after(() => cleanupInstallFixture(fixture))
        installCleanRelease(fixture)
        mkdirSync(join(fixture.installedPlugin, "dist"), { recursive: true })
        writeFileSync(join(fixture.installedPlugin, "dist", "gui-experimental.cjs"), "module.exports = {}\n")
        const before = snapshotTree(fixture.home)

        // Act
        const result = runInstallScript(fixture, ["--verify"])

        // Assert
        assert.notEqual(result.status, 0)
        assert.match(result.stderr, /unexpected top-level entry dist/)
        assert.match(result.stderr, /run \.\/install\.sh to reinstall/)
        assert.deepEqual(snapshotTree(fixture.home), before)
        assert.deepEqual(stagingDirectories(fixture.home), [])
    },
)
