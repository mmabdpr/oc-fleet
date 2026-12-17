/* global module */

const RPC_ID = "oc-fleet"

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
    "list",
    "loop_decision",
    "loop_preflight",
    "loop_status",
    "needs_tick",
    "open_attachment",
    "ping",
    "postmortem_show",
    "postmortems",
    "quota",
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
    "loop_pause",
    "loop_reset",
    "loop_resume",
    "loop_tick",
    "loop_ticker",
    "merge_pr",
    "postmortem_add",
    "postmortem_close",
    "postmortem_update",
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

    const send = async (rpcMethod, input, directory) => {
        const response = await transport.send({ rpcId: RPC_ID, method: rpcMethod, input, directory })
        return unwrapOutput(response, rpcMethod)
    }

    const rootMethod = (rpcMethod) => (root) => {
        const directory = assertRoot(root)
        return send(rpcMethod, { root: directory }, directory)
    }

    const query = {
        ping: rootMethod("ping"),
        loop: rootMethod("loop"),
        call(root, method, params) {
            const directory = assertRoot(root)
            if (!queryMethods.has(method)) {
                throw new Error(`fleet RPC query cannot invoke "${String(method)}"`)
            }
            return send("call", { root: directory, method, params: params || {} }, directory)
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
            return send("tick", input, directory)
        },
        pause: rootMethod("pause"),
        resume: rootMethod("resume"),
        ensure: rootMethod("ensure"),
        call(root, method, params) {
            const directory = assertRoot(root)
            if (!commandMethods.has(method)) {
                throw new Error(`fleet RPC command cannot invoke "${String(method)}"`)
            }
            return send("call", { root: directory, method, params: params || {} }, directory)
        },
    }

    return { query, command }
}

module.exports = { COMMAND_METHODS, QUERY_METHODS, createRpcBridge }
