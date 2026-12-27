import { execFileSync } from "node:child_process"
import { createHash } from "node:crypto"
import fs from "node:fs"
import os from "node:os"
import path from "node:path"
import { fileURLToPath } from "node:url"
import { gzipSync } from "node:zlib"
import { hostExports } from "./host-entry.jsx"

const PINNED_COMMIT = "d98c6c183c72d0f9aa66108721b2a27c04936df2"
const PINNED_LICENSE_SHA256 = "625f0f619133f89bbbb2abe37369613dfa1885eba1e50d02170deb62bb42cb6b"
const PACKAGE_NAME = "opencode-tui-host"
const PACKAGE_VERSION = "2.5.1"
const OUTPUT_NAME = `${PACKAGE_NAME}-${PACKAGE_VERSION}.tgz`

const here = path.dirname(fileURLToPath(import.meta.url))
const slotProvider = path.join(here, "slot-provider.jsx")
const outputPath = path.join(here, OUTPUT_NAME)

const peerDependencies = {
    "@opencode/client": "2.5.1",
    "@opencode/plugin": "2.5.1",
    "@opencode/schema": "2.5.1",
    "@opencode/theme": "2.5.1",
    "@opencode/util": "2.5.1",
    "@opentui/core": "0.9.13",
    "@opentui/keymap": "0.9.13",
    "@opentui/solid": "0.9.13",
    effect: "4.1.0",
    fuzzysort: "3.1.0",
    remeda: "2.26.0",
    "solid-js": "1.9.20",
}

const externalPackages = [
    "solid-js",
    "solid-js/store",
    "solid-js/web",
    "@opentui/core",
    "@opentui/solid",
    "@opentui/keymap",
    "@opencode/plugin",
    "@opencode/plugin/tui",
    "@opencode/client",
    "@opencode/client/solid",
    "@opencode/schema",
    "@opencode/schema/vcs",
    "@opencode/theme",
    "@opencode/theme/tui",
    "@opencode/util",
    "@opencode/util/retry",
    "@opencode/util/flock",
    "effect",
    "remeda",
    "fuzzysort",
    "node:fs",
    "node:path",
    "node:os",
    "node:url",
    "node:crypto",
]

/**
 * @typedef {{
 *   entrypoints: string[]
 *   target: "bun"
 *   format: "esm"
 *   minify: boolean
 *   plugins: import("bun").BunPlugin[]
 *   jsx: { runtime: "automatic"; importSource: string }
 *   external: string[]
 * }} HostBuildOptions
 * @typedef {{ path: string; text: () => Promise<string> }} HostBuildArtifact
 * @typedef {{ success: boolean; logs: unknown[]; outputs: HostBuildArtifact[] }} HostBuildResult
 * @typedef {(options: HostBuildOptions) => Promise<HostBuildResult>} HostBuild
 * @typedef {{ build?: HostBuild }} BuildBundleOptions
 */

/**
 * @param {string} message
 * @returns {never}
 */
export function fail(message) {
    throw new Error(message)
}

/**
 * @param {HostBuildOptions} config
 * @returns {Promise<HostBuildResult>}
 */
async function defaultBuild(config) {
    return /** @type {HostBuildResult} */ (await Bun.build(config))
}

/**
 * @param {string | Buffer} value
 * @returns {string}
 */
function sha256(value) {
    return createHash("sha256").update(value).digest("hex")
}

/**
 * @param {string} checkout
 * @returns {string}
 */
export function verifyCheckout(checkout) {
    const git = (/** @type {string[]} */ args) =>
        execFileSync("git", ["-C", checkout, ...args], { encoding: "utf8" }).trim()
    const head = git(["rev-parse", "HEAD"])
    if (head !== PINNED_COMMIT) {
        fail(`checkout HEAD ${head} does not match pinned OpenCode v2.5.1 commit ${PINNED_COMMIT}`)
    }
    if (git(["status", "--porcelain"]) !== "") {
        fail("checkout must be a clean OpenCode v2.5.1 worktree")
    }
    /** @type {unknown} */
    const tuiPackage = JSON.parse(fs.readFileSync(path.join(checkout, "packages/tui/package.json"), "utf8"))
    if (
        typeof tuiPackage !== "object" ||
        tuiPackage === null ||
        !("name" in tuiPackage) ||
        tuiPackage.name !== "@opencode/tui" ||
        !("version" in tuiPackage) ||
        tuiPackage.version !== PACKAGE_VERSION
    ) {
        fail("checkout packages/tui/package.json does not match @opencode/tui 2.5.1")
    }
    const upstreamLicense = fs.readFileSync(path.join(checkout, "LICENSE"))
    if (sha256(upstreamLicense) !== PINNED_LICENSE_SHA256) {
        fail("checkout LICENSE does not match the pinned MIT notice")
    }
    const checkedInLicense = fs.readFileSync(path.join(here, "LICENSE"))
    if (sha256(checkedInLicense) !== PINNED_LICENSE_SHA256) {
        fail("fixture LICENSE does not match the pinned upstream MIT notice")
    }
    return fs.realpathSync(path.join(checkout, "packages/tui/src"))
}

/**
 * @returns {string}
 */
function generatedEntry() {
    const lines = []
    for (const [exportName, source] of Object.entries(hostExports)) {
        if (!/^[A-Za-z_$][\w$]*$/.test(exportName) || !/^[A-Za-z_$][\w$]*$/.test(source.imported)) {
            fail(`invalid export table entry: ${exportName}`)
        }
        const binding = source.imported === exportName ? exportName : `${source.imported} as ${exportName}`
        lines.push(`export { ${binding} } from ${JSON.stringify(source.module)}`)
    }
    return `${lines.join("\n")}\n`
}

/**
 * @param {string} root
 * @returns {Record<string, string>}
 */
function createStubs(root) {
    const unavailable = (/** @type {string} */ name) =>
        `export const ${name} = () => { throw new Error("${name} unavailable") }`
    return {
        [`${root}/context/client.tsx`]: unavailable("useClient"),
        [`${root}/context/data.tsx`]: unavailable("useData"),
        [`${root}/context/route.tsx`]: unavailable("useRoute"),
        [`${root}/context/runtime.tsx`]: [
            unavailable("useTuiApp"),
            unavailable("useTuiPaths"),
            unavailable("useTuiTerminalEnvironment"),
            unavailable("useTuiStartup"),
            unavailable("useTuiLifecycle"),
        ].join("\n"),
        [`${root}/context/location.tsx`]: unavailable("useLocation"),
        [`${root}/context/attention.tsx`]: unavailable("useAttention"),
        [`${root}/context/storage.tsx`]: [
            unavailable("useStorage"),
            "export const useStorageOptional = () => undefined",
        ].join("\n"),
        [`${root}/context/session-tabs.tsx`]: unavailable("useSessionTabs"),
        [`${root}/context/local.tsx`]: unavailable("useLocal"),
    }
}

/**
 * @param {string} root
 * @param {string} specifier
 * @returns {string | undefined}
 */
function resolveUpstream(root, specifier) {
    const base = path.join(root, specifier.slice("@opencode-tui/".length))
    for (const candidate of [base, `${base}.tsx`, `${base}.ts`, `${base}/index.tsx`, `${base}/index.ts`]) {
        if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) return candidate
    }
    return undefined
}

/**
 * @param {string} root
 * @returns {import("bun").BunPlugin}
 */
function hostPlugin(root) {
    const stubs = createStubs(root)
    return {
        name: "opencode-host-subset",
        setup(build) {
            build.onResolve({ filter: /^@opencode-tui\// }, (args) => {
                const resolved = resolveUpstream(root, args.path)
                if (!resolved) fail(`cannot resolve ${args.path} under ${root}`)
                return { path: resolved }
            })
            build.onResolve({ filter: /^opencode-host\/slot-provider$/ }, () => ({ path: slotProvider }))
            build.onResolve({ filter: /^\.\/context$/ }, (args) => {
                if (path.resolve(args.importer) === path.join(root, "plugin/render.tsx")) {
                    return { path: slotProvider }
                }
                return undefined
            })
            build.onResolve(
                {
                    filter: /^\.\.\/context\/(client|data|route|runtime|location|attention|storage|session-tabs|local)$/,
                },
                (args) => {
                    const full = path.resolve(path.dirname(args.importer), args.path)
                    for (const candidate of [full, `${full}.tsx`, `${full}.ts`]) {
                        if (stubs[candidate]) return { path: candidate, namespace: "stub" }
                    }
                    return undefined
                },
            )
            build.onLoad({ filter: /.*/, namespace: "stub" }, (args) => ({
                contents: stubs[args.path],
                loader: "ts",
            }))
        },
    }
}

/**
 * @param {import("bun").BunPlugin} plugin
 * @param {{ tail: Promise<void> }} queue
 * @returns {import("bun").BunPlugin}
 */
function serializedPlugin(plugin, queue) {
    return {
        name: plugin.name,
        async setup(build) {
            /** @type {import("bun").PluginBuilder} */
            const proxy = {
                config: build.config,
                onStart(callback) {
                    build.onStart(callback)
                    return proxy
                },
                onEnd(callback) {
                    build.onEnd(callback)
                    return proxy
                },
                onBeforeParse(constraints, callback) {
                    build.onBeforeParse(constraints, callback)
                    return proxy
                },
                onLoad(constraints, callback) {
                    build.onLoad(constraints, (args) => {
                        const result = queue.tail.then(() => callback(args))
                        queue.tail = result.then(
                            () => undefined,
                            () => undefined,
                        )
                        return result
                    })
                    return proxy
                },
                onResolve(constraints, callback) {
                    build.onResolve(constraints, callback)
                    return proxy
                },
                module(specifier, callback) {
                    build.module(specifier, callback)
                    return proxy
                },
            }
            await plugin.setup(proxy)
        },
    }
}

/**
 * @param {string} root
 * @param {{ tail: Promise<void> }} queue
 * @returns {Promise<import("bun").BunPlugin[]>}
 */
async function createDefaultPlugins(root, queue) {
    const { createSolidTransformPlugin } = await import("@opentui/solid/bun-plugin")
    return [serializedPlugin(createSolidTransformPlugin(), queue), serializedPlugin(hostPlugin(root), queue)]
}

/**
 * @param {string} root
 * @param {BuildBundleOptions} [options]
 * @returns {Promise<string>}
 */
export async function buildBundle(root, options = {}) {
    const build = options.build ?? defaultBuild
    const staging = fs.mkdtempSync(path.join(os.tmpdir(), "opencode-tui-host-entry-"))
    try {
        const entry = path.join(staging, "entry.jsx")
        fs.writeFileSync(entry, generatedEntry())
        const queue = { tail: Promise.resolve() }
        const plugins = options.build ? [] : await createDefaultPlugins(root, queue)
        const result = await build({
            entrypoints: [entry],
            target: "bun",
            format: "esm",
            minify: true,
            plugins,
            jsx: { runtime: "automatic", importSource: "@opentui/solid" },
            external: externalPackages,
        })
        if (!result.success) {
            for (const log of result.logs) console.error(log)
            fail("host bundle build failed")
        }
        const output = result.outputs.find((artifact) => artifact.path.endsWith(".js"))
        if (!output) fail("host bundle build produced no JavaScript output")
        return await output.text()
    } finally {
        fs.rmSync(staging, { recursive: true, force: true })
    }
}

/**
 * @param {string} name
 * @param {number} size
 * @returns {Buffer}
 */
function tarHeader(name, size) {
    const header = Buffer.alloc(512)
    header.write(name, 0, 100, "utf8")
    header.write("0000644\0", 100, 8, "ascii")
    header.write("0000000\0", 108, 8, "ascii")
    header.write("0000000\0", 116, 8, "ascii")
    header.write(`${size.toString(8).padStart(11, "0")}\0`, 124, 12, "ascii")
    header.write("00000000000\0", 136, 12, "ascii")
    header.fill(0x20, 148, 156)
    header.write("0", 156, 1, "ascii")
    header.write("ustar\0", 257, 6, "ascii")
    header.write("00", 263, 2, "ascii")
    let checksum = 0
    for (const byte of header) checksum += byte
    header.write(`${checksum.toString(8).padStart(6, "0")}\0 `, 148, 8, "ascii")
    return header
}

/**
 * @param {Record<string, string>} files
 * @returns {Buffer}
 */
function createArchive(files) {
    const chunks = []
    for (const name of Object.keys(files).sort()) {
        const content = Buffer.from(files[name], "utf8")
        chunks.push(tarHeader(name, content.length), content)
        const remainder = content.length % 512
        if (remainder !== 0) chunks.push(Buffer.alloc(512 - remainder))
    }
    chunks.push(Buffer.alloc(1024))
    return gzipSync(Buffer.concat(chunks), { level: 9 })
}

/**
 * @param {string} bundle
 * @returns {Buffer}
 */
function createTarball(bundle) {
    const packageJson = {
        name: PACKAGE_NAME,
        version: PACKAGE_VERSION,
        description: "Pinned OpenCode TUI host providers for terminal interaction fixtures",
        license: "MIT",
        type: "module",
        exports: {
            ".": {
                types: "./index.d.ts",
                import: "./index.js",
                default: "./index.js",
            },
        },
        files: ["index.js", "index.d.ts", "LICENSE"],
        peerDependencies: Object.fromEntries(
            Object.entries(peerDependencies).sort(([left], [right]) => left.localeCompare(right)),
        ),
    }
    return createArchive({
        "package/LICENSE": fs.readFileSync(path.join(here, "LICENSE"), "utf8"),
        "package/index.d.ts": fs.readFileSync(path.join(here, "host.d.ts"), "utf8"),
        "package/index.js": bundle,
        "package/package.json": `${JSON.stringify(packageJson, null, 2)}\n`,
    })
}

/**
 * @param {string[]} [argv]
 * @returns {Promise<void>}
 */
export async function main(argv = process.argv.slice(2)) {
    const checkout = argv[0] ?? process.env.OPENCODE_SRC
    if (!checkout) {
        fail("usage: bun test/e2e/fixtures/opencode-host/build.mjs <path-to-opencode-v2.5.1-checkout>")
    }

    const root = verifyCheckout(path.resolve(checkout))
    const firstBundle = await buildBundle(root)
    const secondBundle = await buildBundle(root)
    if (firstBundle !== secondBundle) fail("two clean host bundle rebuilds produced different output")
    const firstArchive = createTarball(firstBundle)
    const secondArchive = createTarball(secondBundle)
    if (!firstArchive.equals(secondArchive)) fail("two clean archive rebuilds produced different output")
    fs.writeFileSync(outputPath, firstArchive)
    console.log(`wrote ${OUTPUT_NAME} (${firstArchive.length} bytes, sha256 ${sha256(firstArchive)})`)
}

async function runCli() {
    try {
        await main()
    } catch (error) {
        console.error(error instanceof Error ? error.message : String(error))
        process.exitCode = 1
    }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    await runCli()
}
