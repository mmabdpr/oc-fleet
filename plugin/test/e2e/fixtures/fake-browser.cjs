#!/usr/bin/env node
/* eslint-disable @typescript-eslint/no-require-imports -- standalone CommonJS browser fixture process */
/* global process, require, setInterval */
// Test-only browser process double for exercising the GUI host adapter's
// startup, CDP, and mouse dispatch contracts. It is not part of the product
// or harness coverage report; the real browser path uses Chrome/Chromium.
const http = require("node:http")
const mode = process.env.FAKE_BROWSER_MODE || "silent"
if (mode === "exit") {
    process.exit(1)
}
if (mode === "stderr-silent") {
    process.stderr.write("browser host stalled\n")
}
const args = process.argv.slice(2)
const portArg = args.find((arg) => arg.startsWith("--remote-debugging-port="))
const port = Number(portArg ? portArg.split("=")[1] : 0)
const cdpModes = ["cdp-error", "cdp-host", "cdp-bad-screenshot", "no-response", "close-on-command"]
if (mode === "silent" || mode === "stderr-silent") {
    setInterval(() => {}, 1000)
} else {
    const server = http.createServer((req, res) => {
        if (mode === "http-500") {
            res.writeHead(500)
            res.end("error")
            return
        }
        if (mode === "empty") {
            res.writeHead(200, { "content-type": "application/json" })
            res.end("[]")
            return
        }
        res.writeHead(200, { "content-type": "application/json" })
        res.end(
            JSON.stringify([
                {
                    type: "page",
                    webSocketDebuggerUrl:
                        mode === "bad-ws"
                            ? "ws://127.0.0.1:1"
                            : mode === "ws-hang"
                              ? `ws://127.0.0.1:${port}/hang`
                              : `ws://127.0.0.1:${port}/cdp`,
                },
            ]),
        )
    })
    if (mode === "ws-hang") {
        server.on("upgrade", (_req, socket) => {
            socket.on("error", () => {})
        })
    }
    if (cdpModes.includes(mode)) {
        const { WebSocketServer } = require("ws")
        const wss = new WebSocketServer({ server, path: "/cdp" })
        const texts = {
            "fleet-title": "Fleet board",
            "fleet-sort-flip-backlog": "↓",
            "fleet-sort-backlog": "Priority",
        }
        let currentUrl = ""
        const selectorKey = (expression) => {
            const match = /data-key=\\?"([^"\\]+)\\?"/.exec(expression)
            return match ? match[1] : ""
        }
        const knownKey = (key) => key !== "" && !key.startsWith("missing")
        const evaluateValue = (expression) => {
            if (expression.includes("\\n")) {
                return { exceptionDetails: { text: "SyntaxError" } }
            }
            if (expression.includes("__fleetNavigationToken === ")) return { result: { value: true } }
            if (expression.includes("globalThis.__fleetHost && globalThis.__fleetHost.ready === true")) {
                return { result: { value: true } }
            }
            if (expression.includes("globalThis.__fleetHost && globalThis.__fleetHost.error")) {
                return { result: { value: currentUrl.includes("mode=error") ? "test host error" : "" } }
            }
            if (expression.includes("el.focus()")) return { result: { value: knownKey(selectorKey(expression)) } }
            if (expression.includes("document.documentElement.scrollWidth")) {
                return { result: { value: { width: 1280, height: 900 } } }
            }
            if (expression === "__fakeMouseLog") return { result: { value: mouseLog } }
            if (expression === "__fakeKeyLog") return { result: { value: keyLog } }
            if (expression === "__fakeEmulationLog") return { result: { value: emulationLog } }
            const key = selectorKey(expression)
            if (expression.includes("querySelectorAll")) {
                const order = key.includes("ready") ? ["T-0202", "T-0203", "T-0201"] : ["T-0102", "T-0103", "T-0101"]
                return { result: { value: order } }
            }
            if (expression.includes("getBoundingClientRect")) {
                if (!knownKey(key)) return { result: { value: null } }
                return { result: { value: { x: 10, y: 20, width: 100, height: 40 } } }
            }
            if (expression.includes("el.getAttribute")) {
                if (!knownKey(key)) return { result: { value: null } }
                return { result: { value: `attribute:${key}` } }
            }
            if (expression.includes("el.textContent")) {
                if (!knownKey(key)) return { result: { value: null } }
                return { result: { value: texts[key] ?? `text:${key}` } }
            }
            if (expression.startsWith("document.querySelector")) {
                return { result: { value: knownKey(key) } }
            }
            if (expression.startsWith("Boolean(document.querySelector")) {
                return { result: { value: knownKey(key) } }
            }
            return { result: { value: undefined } }
        }
        const mouseLog = []
        const keyLog = []
        const emulationLog = []
        const dispatchMouse = (params) => {
            mouseLog.push({ type: params.type, x: params.x, y: params.y, deltaX: params.deltaX, deltaY: params.deltaY })
            if (params.x !== 60 || params.y !== 40) return { error: { message: "unexpected mouse coordinates" } }
            if (params.type === "mouseMoved") {
                if (params.button !== "none" || params.buttons !== 0) {
                    return { error: { message: "invalid mouseMoved" } }
                }
                return { result: {} }
            }
            if (params.type === "mousePressed") {
                if (params.button !== "left" || params.buttons !== 1 || params.clickCount !== 1) {
                    return { error: { message: "invalid mousePressed" } }
                }
                return { result: {} }
            }
            if (params.type === "mouseReleased") {
                if (params.button !== "left" || params.buttons !== 0 || params.clickCount !== 1) {
                    return { error: { message: "invalid mouseReleased" } }
                }
                return { result: {} }
            }
            if (params.type === "mouseWheel") {
                if (params.deltaX !== 0 || params.deltaY !== 120) return { error: { message: "invalid mouseWheel" } }
                return { result: {} }
            }
            return { error: { message: "unknown mouse event" } }
        }
        const respond = (socket, payload) => {
            if (socket.readyState === 1) socket.send(JSON.stringify(payload))
        }
        wss.on("connection", (socket) => {
            if (mode === "no-response") return
            if (mode === "close-on-command") {
                socket.once("message", () => socket.close())
                return
            }
            // Unsolicited CDP events carry no request id; the adapter must
            // ignore them without disturbing pending request waiters.
            socket.send(JSON.stringify({ method: "Fake.event" }))
            socket.on("message", (raw) => {
                const message = JSON.parse(raw.toString())
                if (typeof message.id !== "number") return
                const id = message.id
                if (mode === "cdp-error") {
                    respond(socket, { jsonrpc: "2.0", id, error: {} })
                    return
                }
                const method = message.method
                if (method === "Runtime.enable" || method === "Page.enable") {
                    respond(socket, { id, result: {} })
                    return
                }
                if (method === "Emulation.setDeviceMetricsOverride") {
                    emulationLog.push(message.params)
                    respond(socket, { id, result: {} })
                    return
                }
                if (method === "Page.addScriptToEvaluateOnNewDocument") {
                    respond(socket, { id, result: { identifier: "script-1" } })
                    return
                }
                if (method === "Page.navigate") {
                    currentUrl = message.params.url
                    respond(socket, { id, result: { frameId: "frame-1" } })
                    return
                }
                if (method === "Runtime.evaluate") {
                    respond(socket, { id, result: evaluateValue(message.params.expression) })
                    return
                }
                if (method === "Input.dispatchMouseEvent") {
                    respond(socket, { id, ...dispatchMouse(message.params) })
                    return
                }
                if (method === "Input.dispatchKeyEvent") {
                    const params = message.params
                    keyLog.push({ type: params.type, key: params.key, vk: params.windowsVirtualKeyCode })
                    respond(socket, { id, result: {} })
                    return
                }
                if (method === "Input.insertText") {
                    if (typeof message.params.text !== "string") {
                        respond(socket, { id, error: { message: "invalid insertText" } })
                        return
                    }
                    respond(socket, { id, result: {} })
                    return
                }
                if (method === "Page.captureScreenshot") {
                    respond(socket, {
                        id,
                        result: mode === "cdp-bad-screenshot" ? {} : { data: "iVBORw0KGgo=" },
                    })
                    return
                }
                respond(socket, { id, error: { message: `unsupported CDP method: ${method}` } })
            })
        })
    }
    server.listen(port, "127.0.0.1")
    setInterval(() => {}, 1000)
}
