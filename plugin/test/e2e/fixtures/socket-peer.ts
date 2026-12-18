import net from "node:net"
import { createControlEndpoint } from "../harness/pty.ts"

export type SocketPeer = {
    send(data: string): void
    nextData(): Promise<string>
    close(): void
}

export type SocketPeerServer = {
    socketPath: string
    accept(): Promise<SocketPeer>
    close(): Promise<void>
}

function createSocketPeer(socket: net.Socket): SocketPeer {
    socket.setEncoding("utf8")
    return {
        send(data) {
            socket.write(data)
        },
        nextData() {
            return new Promise<string>((resolve) => socket.once("data", resolve))
        },
        close() {
            socket.destroy()
        },
    }
}

/**
 * Owned test peer around a real Node socket connection. Tests use this adapter
 * instead of handling net.Socket directly.
 */
export async function connectSocketPeer(socketPath: string): Promise<SocketPeer> {
    const socket = net.createConnection(socketPath)
    await new Promise<void>((resolve, reject) => {
        const onError = (error: Error) => {
            socket.destroy()
            reject(error)
        }
        socket.once("error", onError)
        socket.once("connect", () => {
            socket.off("error", onError)
            resolve()
        })
    })
    return createSocketPeer(socket)
}

/**
 * Owned test server around a real Node socket server. The endpoint comes from
 * the harness control-endpoint allocator so socket paths stay under the
 * platform limit.
 */
export async function startSocketPeerServer(): Promise<SocketPeerServer> {
    const endpoint = createControlEndpoint(process.platform)
    const sockets = new Set<net.Socket>()
    const server = net.createServer((socket) => {
        sockets.add(socket)
    })
    await new Promise<void>((resolve, reject) => {
        server.once("error", reject)
        server.listen(endpoint.socketPath, () => resolve())
    })
    return {
        socketPath: endpoint.socketPath,
        accept() {
            return new Promise<SocketPeer>((resolve) => {
                server.once("connection", (socket) => resolve(createSocketPeer(socket)))
            })
        },
        close() {
            for (const socket of sockets) socket.destroy()
            return new Promise<void>((resolve) => {
                server.close(() => {
                    endpoint.cleanup()
                    resolve()
                })
            })
        },
    }
}
