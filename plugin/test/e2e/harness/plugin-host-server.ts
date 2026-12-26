import { readFile } from "node:fs/promises"
import { createServer, type IncomingMessage, type ServerResponse } from "node:http"
import type { AddressInfo } from "node:net"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { boardRpcOutput, createBoardDataPort, type BoardDataPort, type BoardRpcInput } from "./board-data.ts"
import { createSolidBoardBundler, solidBoardModes, type SolidBoardBundler } from "./solid-board-bundle.ts"

const harnessDir = dirname(fileURLToPath(import.meta.url))
const pluginRoot = resolve(harnessDir, "../../..")
const defaultPluginDir = join(pluginRoot, "gui")
const defaultFixtureDir = resolve(harnessDir, "../fixtures")

export type PluginHostServer = {
    url: string
    port: number
    close(): Promise<void>
    /** RPC methods seen by the server, with the routed project directory. */
    rpcCalls(): Array<{ method: string; inner: string; directory: string }>
    clearRpcCalls(): void
}

export type PluginHostServerOptions = {
    boardPort?: BoardDataPort
    pluginDir?: string
    fixtureDir?: string
    /**
     * Opt in to hosting the Solid GUI board at `/solid/` next to the default
     * Psychoscript host. Off by default; the existing routes never change.
     */
    solidBoard?: boolean
    /** Bundler port for the Solid board script; defaults to the in-memory Vite adapter. */
    solidBundler?: SolidBoardBundler
}

function send(res: ServerResponse, status: number, body: string, contentType: string): void {
    res.writeHead(status, { "content-type": contentType })
    res.end(body)
}

async function readBody(req: IncomingMessage): Promise<string> {
    const chunks: Buffer[] = []
    for await (const chunk of req) {
        chunks.push(Buffer.from(chunk))
    }
    return Buffer.concat(chunks).toString("utf8")
}

async function serveFile(res: ServerResponse, path: string, contentType: string): Promise<void> {
    try {
        send(res, 200, await readFile(path, "utf8"), contentType)
    } catch {
        send(res, 404, "not found", "text/plain")
    }
}

/**
 * Owned HTTP adapter for the browser GUI host. It serves the actual packaged
 * Psychoscript GUI modules and the deterministic board RPC port over loopback.
 */
export async function startPluginHostServer(options: PluginHostServerOptions = {}): Promise<PluginHostServer> {
    const port = options.boardPort ?? createBoardDataPort()
    const pluginDir = options.pluginDir ?? defaultPluginDir
    const fixtureDir = options.fixtureDir ?? defaultFixtureDir
    const solidBundler = options.solidBundler ?? createSolidBoardBundler()
    let solidBundle: Promise<string> | undefined
    const rpcCalls: Array<{ method: string; inner: string; directory: string }> = []

    const route = async (req: IncomingMessage, res: ServerResponse): Promise<void> => {
        const url = new URL(req.url as string, "http://127.0.0.1")
        const pathname = url.pathname
        if (req.method === "GET" && pathname === "/") {
            await serveFile(res, join(fixtureDir, "plugin-host.html"), "text/html; charset=utf-8")
            return
        }
        if (options.solidBoard && req.method === "GET" && pathname === "/solid/") {
            const mode = url.searchParams.get("mode")
            if (mode !== null && !(solidBoardModes as readonly string[]).includes(mode)) {
                send(res, 400, `unknown solid board mode: ${mode}`, "text/plain")
                return
            }
            await serveFile(res, join(fixtureDir, "solid-board-host.html"), "text/html; charset=utf-8")
            return
        }
        if (options.solidBoard && req.method === "GET" && pathname === "/solid/board.js") {
            solidBundle ??= solidBundler()
            try {
                send(res, 200, await solidBundle, "text/javascript; charset=utf-8")
            } catch (error) {
                solidBundle = undefined
                const reason = error instanceof Error ? error.message : String(error)
                send(res, 500, `solid board bundle failed: ${reason}`, "text/plain")
            }
            return
        }
        if (req.method === "GET" && pathname === "/fixture/plugin-host.js") {
            await serveFile(res, join(fixtureDir, "plugin-host.js"), "text/javascript; charset=utf-8")
            return
        }
        if (req.method === "GET" && pathname.startsWith("/plugin/")) {
            let name: string
            try {
                name = decodeURIComponent(pathname.slice("/plugin/".length))
            } catch {
                send(res, 404, "not found", "text/plain")
                return
            }
            if (!/^[A-Za-z0-9_.-]+\.js$/.test(name) || name.includes("..")) {
                send(res, 404, "not found", "text/plain")
                return
            }
            await serveFile(res, join(pluginDir, name), "text/javascript; charset=utf-8")
            return
        }
        const rpcPrefix = "/api/rpc/oc-fleet/"
        if (req.method === "POST" && pathname.startsWith(rpcPrefix)) {
            let method: string
            try {
                method = decodeURIComponent(pathname.slice(rpcPrefix.length))
            } catch {
                send(res, 400, "invalid request", "text/plain")
                return
            }
            let input: BoardRpcInput
            try {
                const body = JSON.parse(await readBody(req)) as { input?: BoardRpcInput }
                input = body.input ?? {}
            } catch {
                send(res, 400, "invalid json", "text/plain")
                return
            }
            const output = boardRpcOutput(port, method, input)
            if (output === undefined) {
                send(res, 404, "not found", "text/plain")
                return
            }
            rpcCalls.push({
                method,
                inner: method === "call" ? String(input.method) : method,
                directory: url.searchParams.get("location[directory]") ?? "",
            })
            send(res, 200, JSON.stringify({ output }), "application/json")
            return
        }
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
        server.listen(0, "127.0.0.1", () => resolveListen())
    })
    const address = server.address() as AddressInfo
    return {
        url: `http://127.0.0.1:${address.port}`,
        port: address.port,
        rpcCalls: () => rpcCalls.slice(),
        clearRpcCalls: () => {
            rpcCalls.length = 0
        },
        close() {
            return new Promise<void>((resolveClose) => {
                server.close(() => resolveClose())
                server.closeAllConnections?.()
            })
        },
    }
}
