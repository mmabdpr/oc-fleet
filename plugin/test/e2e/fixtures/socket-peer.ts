import net from "node:net"
import { createControlEndpoint, type ControlEndpoint } from "../harness/pty.ts"

export interface SocketPeer {
    send(data: string): void
    nextData(): Promise<string>
    close(): void
}

export interface SocketPeerServer {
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
 * platform limit, or from a caller that wants the peer to occupy a specific
 * bounded endpoint. The server owns the endpoint cleanup on success or bind
 * failure.
 */
export async function startSocketPeerServer(
    endpoint: ControlEndpoint = createControlEndpoint(process.platform),
): Promise<SocketPeerServer> {
    const sockets = new Set<net.Socket>()
    const server = net.createServer((socket) => {
        sockets.add(socket)
    })
    try {
        await new Promise<void>((resolve, reject) => {
            const onError = (error: Error) => {
                server.off("listening", onListening)
                reject(error)
            }
            const onListening = () => {
                server.off("error", onError)
                resolve()
            }
            server.once("error", onError)
            server.once("listening", onListening)
            server.listen(endpoint.socketPath)
        })
    } catch (error) {
        endpoint.cleanup()
        throw error
    }
    return {
        socketPath: endpoint.socketPath,
        accept() {
            return new Promise<SocketPeer>((resolve) => {
                server.once("connection", (socket) => {
                    resolve(createSocketPeer(socket))
                })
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
