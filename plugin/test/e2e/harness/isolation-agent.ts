/**
 * Root-owned attestation agent for the disposable VM guest.
 *
 * The VM runner starts this program with root privileges inside the disposable
 * guest. It creates a Unix socket in a root-owned, non-writable directory and
 * answers each newline-delimited nonce with the run id and guest repository it
 * was provisioned with. The ordinary test process runs as a non-root user and
 * can connect to the socket but cannot create or replace it, so a hand-written
 * marker file or environment variable cannot impersonate the channel.
 */

import { chmodSync, mkdirSync, unlinkSync, writeFileSync } from "node:fs"
import { existsSync } from "node:fs"
import { createServer, type Server } from "node:net"
import { dirname } from "node:path"

import { isDirectInvocation } from "./isolation-cli.ts"

/** The run binding the agent is provisioned with. */
export type AgentOptions = {
    socketPath: string
    run: string
    repo: string
    readyPath: string
}

/** The subset of the process object the agent needs, injectable for tests. */
export type SignalRuntime = {
    on(signal: "SIGTERM" | "SIGINT", handler: () => void): void
}

/**
 * Parses `--socket`, `--run`, `--repo`, and `--ready` pairs. Every value is
 * required, and every path must be absolute so a relative working directory
 * cannot redirect the channel.
 */
export function parseAgentArgs(argv: readonly string[]): AgentOptions {
    const values = new Map<string, string>()
    for (let index = 0; index < argv.length; index += 2) {
        const flag = argv[index]
        const value = argv[index + 1]
        if (flag === undefined || value === undefined || !flag.startsWith("--")) {
            throw new Error("the isolation agent expects --name value pairs")
        }
        values.set(flag.slice(2), value)
    }
    const socketPath = values.get("socket")
    const run = values.get("run")
    const repo = values.get("repo")
    const readyPath = values.get("ready")
    if (!socketPath) throw new Error("the isolation agent requires --socket")
    if (!run) throw new Error("the isolation agent requires --run")
    if (!repo) throw new Error("the isolation agent requires --repo")
    if (!readyPath) throw new Error("the isolation agent requires --ready")
    for (const [name, value] of [
        ["socket", socketPath],
        ["repo", repo],
        ["ready", readyPath],
    ] as const) {
        if (!value.startsWith("/")) throw new Error(`the isolation agent ${name} path must be absolute`)
    }
    return { socketPath, run, repo, readyPath }
}

/**
 * Creates the root-owned socket and returns the listening server. The ready
 * file is written from the listening callback so the runner never reports a
 * usable channel before the socket accepts connections.
 */
export function startAttestationAgent(options: AgentOptions): Server {
    const directory = dirname(options.socketPath)
    mkdirSync(directory, { recursive: true, mode: 0o755 })
    chmodSync(directory, 0o755)
    if (existsSync(options.socketPath)) unlinkSync(options.socketPath)
    if (existsSync(options.readyPath)) unlinkSync(options.readyPath)
    const server = createServer((socket) => {
        socket.setEncoding("utf8")
        let buffer = ""
        socket.on("data", (chunk: string) => {
            buffer += chunk
            for (;;) {
                const newline = buffer.indexOf("\n")
                if (newline < 0) break
                const nonce = buffer.slice(0, newline)
                buffer = buffer.slice(newline + 1)
                socket.write(JSON.stringify({ run: options.run, repo: options.repo, nonce }) + "\n")
            }
        })
    })
    server.listen(options.socketPath, () => {
        // The socket stays root-owned, but any local test user must be able to
        // connect to it; connecting requires write permission on the socket.
        chmodSync(options.socketPath, 0o666)
        writeFileSync(options.readyPath, "ready\n", { mode: 0o644 })
    })
    return server
}

/**
 * Starts the agent and closes it on termination signals. The helper returns the
 * server so a test can exercise the same wiring without a real signal.
 */
export function agentMain(argv: readonly string[], runtime: SignalRuntime = process): Server {
    const options = parseAgentArgs(argv)
    const server = startAttestationAgent(options)
    const shutdown = () => {
        server.close()
    }
    runtime.on("SIGTERM", shutdown)
    runtime.on("SIGINT", shutdown)
    return server
}

if (isDirectInvocation(import.meta.url, process.argv[1])) {
    try {
        agentMain(process.argv.slice(2))
    } catch (error) {
        process.stderr.write(`isolation agent: ${String(error)}\n`)
        process.exitCode = 1
    }
}
