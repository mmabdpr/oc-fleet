/**
 * One-shot client for the runner-owned isolation channel.
 *
 * The host-execution guard runs this program as a child process so it can make
 * a synchronous decision before resolving or spawning any UI executable. The
 * program sends one nonce, prints the channel's JSON answer, and exits. A
 * dedicated program keeps the socket handshake covered by its own tests instead
 * of hiding it in an inline child-process string.
 */

import { connect } from "node:net"

import { isDirectInvocation } from "./isolation-cli.ts"

/**
 * Sends ``nonce`` to the Unix socket and resolves with the first response line.
 * The promise rejects on a missing socket, a connection error, a premature
 * close, or a timeout; every failure makes the guard refuse a launch.
 */
export function probeIsolationChannel(socketPath: string, nonce: string, timeoutMs = 2000): Promise<string> {
    return new Promise((resolve, reject) => {
        const socket = connect(socketPath)
        let buffer = ""
        let settled = false
        const finish = (error: Error | null, value: string) => {
            if (settled) return
            settled = true
            clearTimeout(timer)
            socket.destroy()
            if (error === null) resolve(value)
            else reject(error)
        }
        const timer = setTimeout(() => {
            finish(new Error(`the isolation channel did not answer within ${timeoutMs} ms`), "")
        }, timeoutMs)
        socket.setEncoding("utf8")
        socket.on("connect", () => {
            socket.write(nonce + "\n")
        })
        socket.on("data", (chunk: string) => {
            buffer += chunk
            const newline = buffer.indexOf("\n")
            if (newline < 0) return
            finish(null, buffer.slice(0, newline))
        })
        socket.on("error", (error) => {
            finish(error, "")
        })
        socket.on("close", () => {
            finish(new Error("the isolation channel closed before answering"), "")
        })
    })
}

/** CLI entry point; the writer is injected so tests never touch real stdout. */
export async function probeMain(
    argv: readonly string[],
    write: (text: string) => void = (text) => {
        process.stdout.write(text)
    },
): Promise<void> {
    const socketPath = argv[0]
    const nonce = argv[1]
    if (!socketPath || !nonce) throw new Error("usage: isolation-probe <socket> <nonce>")
    write(await probeIsolationChannel(socketPath, nonce))
}

if (isDirectInvocation(import.meta.url, process.argv[1])) {
    probeMain(process.argv.slice(2)).catch((error) => {
        process.stderr.write(`isolation probe: ${String(error)}\n`)
        process.exitCode = 1
    })
}
