/* global module */

const RPC_ID = "oc-fleet"

// Browser-side deadlines keep the panel independent of the host request
// timeout. Reads and short lifecycle commands answer quickly; writes that use
// git, network, or external tools get a longer but still bounded budget.
const DEFAULT_TIMEOUT_MS = 30_000
const DEFAULT_COMMAND_TIMEOUT_MS = 620_000

function deadlineText(method, timeoutMs) {
    const seconds = Math.max(1, Math.round(timeoutMs / 1000))
    return (
        `Fleet request "${method}" did not finish within ${seconds} seconds, so the panel stopped waiting for it. ` +
        "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart."
    )
}

// The host request boundary reports its own timeout as a bare "timeout" value
// or as a request/URL description ending in ": timeout". Only those two raw
// host shapes are translated. Backend errors that merely mention a timeout or
// a deadline keep their own message so real failures are not mislabeled.
const HOST_TIMEOUT = /^\s*timeout\s*$|:\s*timeout\s*$/i

// Read methods that do real git or network work and outlive the
// short query budget. They share the long ceiling with write commands so the
// panel never claims the engine stopped while the work is still running.
const LONG_QUERY_METHODS = new Set(["export", "open_attachment", "sync_plan"])

function normalizeTransportFailure(error, method, timeoutMs) {
    const message = error instanceof Error ? error.message : String(error)
    if (!HOST_TIMEOUT.test(message) || /engine timed out/i.test(message)) {
        return error instanceof Error ? error : new Error(message)
    }
    return new Error(deadlineText(method, timeoutMs))
}

function withDeadline(promise, timeoutMs, method, timers) {
    let handle
    const deadline = new Promise((_, reject) => {
        handle = timers.setTimer(() => reject(new Error(deadlineText(method, timeoutMs))), timeoutMs)
    })
    return Promise.race([promise, deadline]).finally(() => timers.clearTimer(handle))
}

// Engine methods that only read state. The shell and bridge route these
// through the query port; a command or write method is rejected before the
// transport is touched.
const QUERY_METHODS = Object.freeze([
    "attachments",
    "board",
    "board_review_status",
    "board_tasks",
    "context",
    "delivery_list",
    "delivery_status",
    "doctor",
    "export",
    "glossary",
    "list",
    "loop_preflight",
    "loop_status",
    "model_selections",
    "needs_tick",
    "open_attachment",
    "ping",
    "postmortem_show",
    "postmortems",
    "rule_show",
    "rules",
    "rules_review_status",
    "show",
    "stats",
    "status",
    "sync_plan",
    "sync_status",
])

// Engine and plugin handlers that mutate fleet state. They are reachable only
// through the command port and the existing server command handlers.
const COMMAND_METHODS = Object.freeze([
    "add",
    "archive",
    "assume",
    "attach",
    "attach_file",
    "block",
    "board_review",
    "board_review_complete",
    "cancel",
    "checkpoint",
    "claim",
    "claim_next",
    "deliver",
    "delivery",
    "delivery_review",
    "dep",
    "ensure",
    "finish",
    "gc",
    "handoff",
    "heartbeat",
    "import",
    "init",
    "integrate",
    "log",
    "loop_decision",
    "loop_pause",
    "loop_reset",
    "loop_resume",
    "loop_restart",
    "loop_tick",
    "loop_ticker",
    "merge_pr",
    "model_recover",
    "postmortem_add",
    "postmortem_close",
    "postmortem_update",
    "quota",
    "recover",
    "refine",
    "remove_attachment",
    "restore",
    "retry",
    "review",
    "rule_add",
    "rule_archive",
    "rule_update",
    "rules_review",
    "rules_review_complete",
    "set_model_selections",
    "submit",
    "sync_disable",
    "sync_enable",
    "sync_now",
    "tool",
    "unblock",
    "verify",
])

const queryMethods = new Set(QUERY_METHODS)
const commandMethods = new Set(COMMAND_METHODS)

function assertRoot(root) {
    if (typeof root !== "string") {
        throw new Error("fleet RPC request requires a project root")
    }
    const directory = root.trim()
    if (directory.length === 0) {
        throw new Error("fleet RPC request requires a project root")
    }
    return directory
}

function responseMessage(response) {
    const body = typeof response.json === "object" && response.json !== null ? response.json : {}
    const error = body.error
    const objectMessage = error && typeof error === "object" ? error.message : undefined
    const message =
        typeof error === "string"
            ? error
            : typeof objectMessage === "string"
              ? objectMessage
              : typeof body.message === "string"
                ? body.message
                : typeof response.error === "string"
                  ? response.error
                  : ""
    return message.length > 0 ? message : `fleet RPC request failed (${response.status})`
}

function unwrapOutput(response, rpcMethod) {
    if (!response || response.ok !== true) {
        throw new Error(responseMessage(response || {}))
    }
    const body = response.json
    if (body && typeof body === "object") {
        if ("output" in body) {
            return body.output
        }
        if (body.data && typeof body.data === "object" && "output" in body.data) {
            return body.data.output
        }
    }
    throw new Error(`fleet RPC ${rpcMethod} response did not include output`)
}

function createRpcBridge(options) {
    const transport = options && options.transport
    if (!transport || typeof transport.send !== "function") {
        throw new TypeError("fleet RPC bridge requires a transport with send()")
    }
    const timers = options && options.timers
    if (!timers || typeof timers.setTimer !== "function" || typeof timers.clearTimer !== "function") {
        throw new TypeError("fleet RPC bridge requires timers with setTimer() and clearTimer()")
    }

    const queryTimeoutMs = (options && options.timeoutMs) || DEFAULT_TIMEOUT_MS
    const commandTimeoutMs = (options && options.commandTimeoutMs) || DEFAULT_COMMAND_TIMEOUT_MS

    const send = async (rpcMethod, input, directory, timeoutMs) => {
        const label = rpcMethod === "call" && typeof input.method === "string" ? `call ${input.method}` : rpcMethod
        let response
        try {
            response = await withDeadline(
                transport.send({ rpcId: RPC_ID, method: rpcMethod, input, directory }),
                timeoutMs,
                label,
                timers,
            )
            return unwrapOutput(response, rpcMethod)
        } catch (error) {
            throw normalizeTransportFailure(error, label, timeoutMs)
        }
    }

    const rootMethod = (rpcMethod, timeoutMs) => (root) => {
        const directory = assertRoot(root)
        return send(rpcMethod, { root: directory }, directory, timeoutMs)
    }

    const query = {
        ping: rootMethod("ping", queryTimeoutMs),
        loop: rootMethod("loop", queryTimeoutMs),
        call(root, method, params) {
            const directory = assertRoot(root)
            if (!queryMethods.has(method)) {
                throw new Error(`fleet RPC query cannot invoke "${String(method)}"`)
            }
            const timeoutMs = LONG_QUERY_METHODS.has(method) ? commandTimeoutMs : queryTimeoutMs
            return send("call", { root: directory, method, params: params || {} }, directory, timeoutMs)
        },
    }

    const command = {
        tick(root, options) {
            const directory = assertRoot(root)
            const input = { root: directory }
            const settings = options || {}
            if (settings.force !== undefined) {
                input.force = settings.force
            }
            if (settings.parent !== undefined) {
                input.parent = settings.parent
            }
            return send("tick", input, directory, commandTimeoutMs)
        },
        restartLoop(root, options) {
            const directory = assertRoot(root)
            const input = { root: directory }
            const settings = options || {}
            if (settings.expectedSession !== undefined) {
                input.expected_session = settings.expectedSession
            }
            if (settings.parent !== undefined) {
                input.parent = settings.parent
            }
            return send("restart_loop", input, directory, commandTimeoutMs)
        },
        pause: rootMethod("pause", queryTimeoutMs),
        resume: rootMethod("resume", queryTimeoutMs),
        ensure: rootMethod("ensure", queryTimeoutMs),
        call(root, method, params) {
            const directory = assertRoot(root)
            if (!commandMethods.has(method)) {
                throw new Error(`fleet RPC command cannot invoke "${String(method)}"`)
            }
            return send("call", { root: directory, method, params: params || {} }, directory, commandTimeoutMs)
        },
    }

    return { query, command }
}

module.exports = { COMMAND_METHODS, QUERY_METHODS, createRpcBridge }
