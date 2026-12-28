import { readdir, readFile } from "node:fs/promises"
import { createServer, type IncomingMessage, type ServerResponse } from "node:http"
import { createRequire } from "node:module"
import type { AddressInfo } from "node:net"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { boardRpcOutput, createBoardDataPort, type BoardDataPort, type BoardRpcInput } from "./board-data.ts"

const harnessDir = dirname(fileURLToPath(import.meta.url))
const pluginRoot = resolve(harnessDir, "../../..")
const defaultFixtureDir = resolve(harnessDir, "../fixtures")

export interface PluginGui {
    packageRoot: string
    manifestPath: string
    guiDir: string
    entry: string
    entryPath: string
    contract: string
    modules: string[]
}

export interface PluginHostServer {
    url: string
    port: number
    close(): Promise<void>
    /** RPC methods seen by the server, with the routed project directory. */
    rpcCalls(): RecordedRpcCall[]
    clearRpcCalls(): void
}

export interface RecordedRpcCall {
    method: string
    inner: string
    directory: string
}

export interface PluginHostServerOptions {
    boardPort?: BoardDataPort
    packageRoot?: string
    fixtureDir?: string
}

interface PackageMetadata {
    name?: unknown
}

const rpcInputStringKeys = ["method", "root", "expected_session", "parent"] as const

/**
 * Strictly parses the top-level TOML key/value manifest a Psychoscript GUI
 * package declares. Duplicate keys, unsupported lines, and invalid values fail
 * closed before an entry can be resolved, matching the Desktop host contract.
 */
export function parsePluginManifest(source: string, manifestPath: string): Record<string, unknown> {
    const values: Record<string, unknown> = {}
    for (const line of source.split(/\r?\n/)) {
        const trimmed = line.trim()
        if (trimmed.length === 0 || trimmed.startsWith("#")) continue
        const match = /^([A-Za-z_][A-Za-z0-9_-]*)\s*=\s*(.+)$/.exec(trimmed)
        if (!match) {
            throw new Error(`plugin manifest ${manifestPath} has an invalid line: ${line}`)
        }
        const key = match[1]
        if (Object.hasOwn(values, key)) {
            throw new Error(`plugin manifest ${manifestPath} has a duplicate key ${key}`)
        }
        try {
            values[key] = JSON.parse(match[2])
        } catch (error) {
            throw new Error(`plugin manifest ${manifestPath} has an invalid value for ${key}`, { cause: error })
        }
    }
    return values
}

/**
 * Resolves the package's single GUI export and manifest entry once so the
 * server, browser fixture, and package smoke test all load the same runtime.
 */
export async function resolvePluginGui(packageRoot: string = pluginRoot): Promise<PluginGui> {
    const packagePath = join(packageRoot, "package.json")
    const metadata = JSON.parse(await readFile(packagePath, "utf8")) as PackageMetadata
    if (typeof metadata.name !== "string") {
        throw new Error(`plugin package at ${packagePath} has no package name`)
    }
    let manifestPath: string
    try {
        manifestPath = createRequire(packagePath).resolve(`${metadata.name}/gui-experimental`)
    } catch (error) {
        throw new Error(`package ${metadata.name} does not export ./gui-experimental`, { cause: error })
    }
    if (!manifestPath.endsWith(".toml")) {
        throw new Error(`package ${metadata.name} export ./gui-experimental must resolve to a plugin.toml manifest`)
    }
    const manifest = parsePluginManifest(await readFile(manifestPath, "utf8"), manifestPath)
    const entry = manifest.entry
    if (entry === undefined) {
        throw new Error(`plugin manifest ${manifestPath} has no entry`)
    }
    if (typeof entry !== "string" || !/^[A-Za-z0-9][A-Za-z0-9_.-]*\.js$/.test(entry)) {
        const entryLabel = typeof entry === "string" ? entry : JSON.stringify(entry)
        throw new Error(`plugin manifest ${manifestPath} has an invalid entry ${entryLabel}`)
    }
    const guiDir = dirname(manifestPath)
    const modules = (await readdirGuiModules(guiDir)).sort()
    if (!modules.includes(entry)) {
        throw new Error(`plugin manifest ${manifestPath} entry ${entry} is missing`)
    }
    const contract = manifest.contract
    if (typeof contract !== "string" || contract.length === 0) {
        throw new Error(`plugin manifest ${manifestPath} has an invalid contract`)
    }
    return { packageRoot, manifestPath, guiDir, entry, entryPath: join(guiDir, entry), contract, modules }
}

async function readdirGuiModules(guiDir: string): Promise<string[]> {
    return (await readdir(guiDir)).filter((name) => name.endsWith(".js"))
}

function send(res: ServerResponse, status: number, body: string, contentType: string): void {
    res.writeHead(status, { "content-type": contentType })
    res.end(body)
}

async function readBody(req: IncomingMessage): Promise<string> {
    const chunks: Buffer[] = []
    for await (const chunk of req) {
        chunks.push(chunk as Buffer)
    }
    return Buffer.concat(chunks).toString("utf8")
}

function isRecord(value: unknown): value is Record<string, unknown> {
    return typeof value === "object" && value !== null && !Array.isArray(value)
}

function narrowRpcInput(value: unknown): BoardRpcInput | undefined {
    if (value === undefined) return {}
    if (!isRecord(value)) return undefined
    const input: BoardRpcInput = {}
    for (const key of rpcInputStringKeys) {
        const field = value[key]
        if (field === undefined) continue
        if (typeof field !== "string") return undefined
        input[key] = field
    }
    if (value.params !== undefined) {
        if (!isRecord(value.params)) return undefined
        input.params = value.params
    }
    return input
}

function narrowRpcEnvelope(value: unknown): BoardRpcInput | undefined {
    if (!isRecord(value)) return undefined
    return narrowRpcInput(value.input)
}

async function serveFile(res: ServerResponse, path: string, contentType: string): Promise<void> {
    try {
        send(res, 200, await readFile(path, "utf8"), contentType)
    } catch {
        send(res, 404, "not found", "text/plain")
    }
}

async function composeFixtureHostSource(fixtureDir: string, gui: PluginGui): Promise<string> {
    const hostSource = await readFile(join(fixtureDir, "plugin-host.js"), "utf8")
    const factories = await Promise.all(
        gui.modules.map(async (name) => {
            const moduleSource = await readFile(join(gui.guiDir, name), "utf8")
            return `    ${JSON.stringify(name)}: function (require, module, exports, task) {\n${moduleSource}\n    },`
        }),
    )
    const manifest = JSON.stringify({ entry: gui.entry, contract: gui.contract })
    return `${hostSource}\nbootFixtureHost({\n${factories.join("\n")}\n}, ${manifest});\n`
}

async function handleFixtureHostRoute(
    req: IncomingMessage,
    res: ServerResponse,
    pathname: string,
    fixtureDir: string,
    gui: PluginGui,
): Promise<boolean> {
    if (req.method !== "GET" || pathname !== "/fixture/plugin-host.js") return false
    try {
        const source = await composeFixtureHostSource(fixtureDir, gui)
        send(res, 200, source, "text/javascript; charset=utf-8")
    } catch (error) {
        send(res, 500, `fixture host failed: ${String(error)}`, "text/plain")
    }
    return true
}

async function handlePluginModuleRoute(
    req: IncomingMessage,
    res: ServerResponse,
    pathname: string,
    gui: PluginGui,
    entryUrl: string,
): Promise<boolean> {
    if (req.method === "GET" && pathname === entryUrl) {
        await serveFile(res, gui.entryPath, "text/javascript; charset=utf-8")
        return true
    }
    if (req.method !== "GET" || !pathname.startsWith("/plugin/")) return false
    let name: string
    try {
        name = decodeURIComponent(pathname.slice("/plugin/".length))
    } catch {
        send(res, 404, "not found", "text/plain")
        return true
    }
    if (!/^[A-Za-z0-9_.-]+\.js$/.test(name) || name.includes("..")) {
        send(res, 404, "not found", "text/plain")
        return true
    }
    await serveFile(res, join(gui.guiDir, name), "text/javascript; charset=utf-8")
    return true
}

async function handleRpcRoute(
    req: IncomingMessage,
    res: ServerResponse,
    url: URL,
    pathname: string,
    port: BoardDataPort,
    rpcCalls: RecordedRpcCall[],
): Promise<boolean> {
    const rpcPrefix = "/api/rpc/oc-fleet/"
    if (req.method !== "POST" || !pathname.startsWith(rpcPrefix)) return false
    let method: string
    try {
        method = decodeURIComponent(pathname.slice(rpcPrefix.length))
    } catch {
        send(res, 400, "invalid request", "text/plain")
        return true
    }
    let envelope: unknown
    try {
        envelope = JSON.parse(await readBody(req))
    } catch {
        send(res, 400, "invalid json", "text/plain")
        return true
    }
    const input = narrowRpcEnvelope(envelope)
    if (input === undefined) {
        send(res, 400, "invalid payload", "text/plain")
        return true
    }
    const output = boardRpcOutput(port, method, input)
    if (output === undefined) {
        send(res, 404, "not found", "text/plain")
        return true
    }
    rpcCalls.push({
        method,
        inner: method === "call" ? String(input.method) : method,
        directory: url.searchParams.get("location[directory]") ?? "",
    })
    send(res, 200, JSON.stringify({ output }), "application/json")
    return true
}

/**
 * Owned HTTP adapter for the browser GUI host. It serves the resolved packaged
 * Psychoscript GUI modules and the deterministic board RPC port over loopback.
 */
export async function startPluginHostServer(options: PluginHostServerOptions = {}): Promise<PluginHostServer> {
    const port = options.boardPort ?? createBoardDataPort()
    const gui = await resolvePluginGui(options.packageRoot)
    const fixtureDir = options.fixtureDir ?? defaultFixtureDir
    const rpcCalls: RecordedRpcCall[] = []
    const entryUrl = "/plugin/entry.js"

    const route = async (req: IncomingMessage, res: ServerResponse): Promise<void> => {
        const url = new URL(String(req.url), "http://127.0.0.1")
        const pathname = url.pathname
        if (req.method === "GET" && pathname === "/") {
            await serveFile(res, join(fixtureDir, "plugin-host.html"), "text/html; charset=utf-8")
            return
        }
        if (await handleFixtureHostRoute(req, res, pathname, fixtureDir, gui)) return
        if (req.method === "GET" && pathname === "/plugin/modules.json") {
            const modules = gui.modules.map((name) => ({
                name,
                url: name === gui.entry ? entryUrl : `/plugin/${name}`,
            }))
            send(res, 200, JSON.stringify({ entry: { name: gui.entry, url: entryUrl }, modules }), "application/json")
            return
        }
        if (await handlePluginModuleRoute(req, res, pathname, gui, entryUrl)) return
        if (await handleRpcRoute(req, res, url, pathname, port, rpcCalls)) return
        send(res, 404, "not found", "text/plain")
    }
    const handle = async (req: IncomingMessage, res: ServerResponse): Promise<void> => {
        try {
            await route(req, res)
        } catch (error) {
            const message = error instanceof Error ? error.message : String(error)
            res.writeHead(500, { "content-type": "application/json" })
            res.end(JSON.stringify({ error: { message }, message }))
        }
    }
    const server = createServer((req, res) => {
        void handle(req, res)
    })

    await new Promise<void>((resolveListen, rejectListen) => {
        server.once("error", rejectListen)
        server.listen(0, "127.0.0.1", () => {
            resolveListen()
        })
    })
    const address = server.address() as AddressInfo
    return {
        url: `http://127.0.0.1:${String(address.port)}`,
        port: address.port,
        rpcCalls: () => rpcCalls.slice(),
        clearRpcCalls: () => {
            rpcCalls.length = 0
        },
        close() {
            return new Promise<void>((resolveClose) => {
                server.close(() => {
                    resolveClose()
                })
                server.closeAllConnections()
            })
        },
    }
}
