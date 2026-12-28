#!/usr/bin/env node
// Test-only browser process double for exercising the GUI host adapter's
// startup, CDP, and mouse dispatch contracts. It is not part of the product
// or harness coverage report; the real browser path uses Chrome/Chromium.

/**
 * @typedef {{ exceptionDetails?: { text: string }; result?: { value?: unknown } }} CdpResult
 * @typedef {{
 *   type?: unknown;
 *   x?: unknown;
 *   y?: unknown;
 *   deltaX?: unknown;
 *   deltaY?: unknown;
 *   button?: unknown;
 *   buttons?: unknown;
 *   clickCount?: unknown;
 * }} MouseParams
 * @typedef {{ type?: unknown; key?: unknown; windowsVirtualKeyCode?: unknown }} KeyParams
 * @typedef {{ type?: unknown; x?: unknown; y?: unknown; deltaX?: unknown; deltaY?: unknown }} MouseLogEntry
 * @typedef {{ type?: unknown; key?: unknown; vk?: unknown }} KeyLogEntry
 */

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
const cdpModes = new Set(["cdp-error", "cdp-host", "cdp-bad-screenshot", "no-response", "close-on-command"])

async function startBrowsers() {
    const http = await import("node:http")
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
    if (cdpModes.has(mode)) {
        const { WebSocketServer } = await import("ws")
        const wss = new WebSocketServer({ server, path: "/cdp" })
        /** @type {Record<string, string>} */
        const texts = {
            "fleet-title": "Fleet board",
            "fleet-sort-flip-backlog": "↓",
            "fleet-sort-backlog": "Priority",
        }
        let currentUrl = ""
        /**
         * @param {string} expression
         * @returns {string}
         */
        const selectorKey = (expression) => {
            const match = /data-key=\\?"([^"\\]+)\\?"/.exec(expression)
            return match ? match[1] : ""
        }
        /**
         * @param {string} key
         * @returns {boolean}
         */
        const knownKey = (key) => key !== "" && !key.startsWith("missing")
        /**
         * @param {unknown} value
         * @returns {Record<string, unknown>}
         */
        const asRecord = (value) => {
            if (typeof value === "object" && value !== null) return /** @type {Record<string, unknown>} */ (value)
            return {}
        }
        /**
         * @param {string} expression
         * @returns {CdpResult}
         */
        const evaluateQuery = (expression) => {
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
        /**
         * @param {string} expression
         * @returns {CdpResult}
         */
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
            return evaluateQuery(expression)
        }
        /** @type {MouseLogEntry[]} */
        const mouseLog = []
        /** @type {KeyLogEntry[]} */
        const keyLog = []
        /**
         * @param {MouseParams} params
         * @returns {{ error: { message: string } } | { result: Record<string, never> }}
         */
        const mouseMovedResult = (params) => {
            if (params.button !== "none" || params.buttons !== 0) {
                return { error: { message: "invalid mouseMoved" } }
            }
            return { result: {} }
        }
        /**
         * @param {MouseParams} params
         * @returns {{ error: { message: string } } | { result: Record<string, never> }}
         */
        const mousePressedResult = (params) => {
            if (params.button !== "left" || params.buttons !== 1 || params.clickCount !== 1) {
                return { error: { message: "invalid mousePressed" } }
            }
            return { result: {} }
        }
        /**
         * @param {MouseParams} params
         * @returns {{ error: { message: string } } | { result: Record<string, never> }}
         */
        const mouseReleasedResult = (params) => {
            if (params.button !== "left" || params.buttons !== 0 || params.clickCount !== 1) {
                return { error: { message: "invalid mouseReleased" } }
            }
            return { result: {} }
        }
        /**
         * @param {MouseParams} params
         * @returns {{ error: { message: string } } | { result: Record<string, never> }}
         */
        const mouseWheelResult = (params) => {
            if (params.deltaX !== 0 || params.deltaY !== 120) return { error: { message: "invalid mouseWheel" } }
            return { result: {} }
        }
        /**
         * @param {MouseParams} params
         * @returns {{ error: { message: string } } | { result: Record<string, never> }}
         */
        const dispatchMouse = (params) => {
            mouseLog.push({ type: params.type, x: params.x, y: params.y, deltaX: params.deltaX, deltaY: params.deltaY })
            if (params.x !== 60 || params.y !== 40) return { error: { message: "unexpected mouse coordinates" } }
            if (params.type === "mouseMoved") return mouseMovedResult(params)
            if (params.type === "mousePressed") return mousePressedResult(params)
            if (params.type === "mouseReleased") return mouseReleasedResult(params)
            if (params.type === "mouseWheel") return mouseWheelResult(params)
            return { error: { message: "unknown mouse event" } }
        }
        /**
         * @param {import("ws").WebSocket} socket
         * @param {unknown} payload
         * @returns {void}
         */
        const respond = (socket, payload) => {
            if (socket.readyState === 1) socket.send(JSON.stringify(payload))
        }
        /**
         * @param {import("ws").WebSocket} socket
         * @param {number} id
         * @param {string} method
         * @param {unknown} rawParams
         * @returns {void}
         */
        const handleMethod = (socket, id, method, rawParams) => {
            const params = asRecord(rawParams)
            if (method === "Runtime.enable" || method === "Page.enable") {
                respond(socket, { id, result: {} })
                return
            }
            if (method === "Page.addScriptToEvaluateOnNewDocument") {
                respond(socket, { id, result: { identifier: "script-1" } })
                return
            }
            if (method === "Page.navigate") {
                currentUrl = typeof params.url === "string" ? params.url : ""
                respond(socket, { id, result: { frameId: "frame-1" } })
                return
            }
            if (method === "Runtime.evaluate") {
                const expression = typeof params.expression === "string" ? params.expression : ""
                respond(socket, { id, result: evaluateValue(expression) })
                return
            }
            if (method === "Input.dispatchMouseEvent") {
                respond(socket, { id, ...dispatchMouse(/** @type {MouseParams} */ (params)) })
                return
            }
            if (method === "Input.dispatchKeyEvent") {
                const keyParams = /** @type {KeyParams} */ (params)
                keyLog.push({ type: keyParams.type, key: keyParams.key, vk: keyParams.windowsVirtualKeyCode })
                respond(socket, { id, result: {} })
                return
            }
            if (method === "Input.insertText") {
                if (typeof params.text !== "string") {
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
        }
        /**
         * @param {import("ws").WebSocket} socket
         * @param {import("ws").RawData} raw
         * @returns {void}
         */
        const handleMessage = (socket, raw) => {
            const message = asRecord(JSON.parse(raw.toString()))
            if (typeof message.id !== "number") return
            const id = message.id
            if (mode === "cdp-error") {
                respond(socket, { jsonrpc: "2.0", id, error: {} })
                return
            }
            const method = typeof message.method === "string" ? message.method : ""
            handleMethod(socket, id, method, message.params)
        }
        /**
         * @param {import("ws").WebSocket} socket
         * @returns {void}
         */
        const handleConnection = (socket) => {
            if (mode === "no-response") return
            if (mode === "close-on-command") {
                socket.once("message", () => socket.close())
                return
            }
            // Unsolicited CDP events carry no request id; the adapter must
            // ignore them without disturbing pending request waiters.
            socket.send(JSON.stringify({ method: "Fake.event" }))
            socket.on("message", (raw) => {
                handleMessage(socket, raw)
            })
        }
        wss.on("connection", handleConnection)
    }
    server.listen(port, "127.0.0.1")
    setInterval(() => {}, 1000)
}

if (mode === "silent" || mode === "stderr-silent") {
    setInterval(() => {}, 1000)
} else {
    void startBrowsers()
}
