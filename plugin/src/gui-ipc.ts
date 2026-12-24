import { Ipc } from "@opencode/plugin/gui"
import { Schema } from "effect"
import { FORCE_TICK_PROMPT, TICK_PROMPT } from "./loop-session.ts"

const logRecordFields = new Set([
    "event",
    "level",
    "outcome",
    "dur_us",
    "corr",
    "span",
    "parent",
    "task",
    "session",
    "attrs",
])

const logAttrs = Schema.Record(Schema.String, Schema.Union([Schema.String, Schema.Number, Schema.Boolean])).check(
    Schema.makeFilter((attrs) => (!Object.hasOwn(attrs, "origin") ? undefined : "origin is assigned by the server")),
)

const logRecord = Schema.StructWithRest(
    Schema.Struct({
        event: Schema.String,
        level: Schema.optional(Schema.String),
        outcome: Schema.optional(Schema.String),
        dur_us: Schema.optional(Schema.Number),
        corr: Schema.optional(Schema.String),
        span: Schema.optional(Schema.String),
        parent: Schema.optional(Schema.String),
        task: Schema.optional(Schema.String),
        session: Schema.optional(Schema.String),
        attrs: logAttrs,
    }),
    [Schema.Record(Schema.String, Schema.Unknown)],
).check(
    Schema.makeFilter((record) =>
        Object.keys(record).every((key) => logRecordFields.has(key)) ? undefined : "log record has unknown fields",
    ),
)

const logInput = Schema.StructWithRest(
    Schema.Struct({
        root: Schema.String,
        records: Schema.Array(logRecord).check(Schema.isMaxLength(64)),
    }),
    [Schema.Record(Schema.String, Schema.Unknown)],
).check(
    Schema.makeFilter((input) =>
        Object.keys(input).every((key) => key === "root" || key === "records")
            ? undefined
            : "log input has unknown fields",
    ),
)

/**
 * GUI bridge to the local OpenCode server.
 *
 * The GUI's `ctx.client` is the desktop app's server client. In some desktop windows that client is
 * unavailable even though the sidecar server is healthy. Main always has the sidecar endpoint and its auth
 * headers, so the GUI calls the server RPC through this IPC instead of through `ctx.client`.
 */
export const FleetGui = Ipc.define({
    id: "oc-fleet.gui",
    methods: {
        call: {
            input: Schema.Struct({
                root: Schema.String,
                method: Schema.String,
                params: Schema.optional(Schema.Record(Schema.String, Schema.Unknown)),
            }),
            output: Schema.Unknown,
        },
        log: {
            input: logInput,
            output: Schema.Unknown,
        },
        ensure: {
            input: Schema.Struct({ root: Schema.String }),
            output: Schema.Unknown,
        },
        tick: {
            input: Schema.Struct({
                root: Schema.String,
                force: Schema.optional(Schema.Boolean),
                parent: Schema.optional(Schema.String),
            }),
            output: Schema.Unknown,
        },
        pause: {
            input: Schema.Struct({ root: Schema.String }),
            output: Schema.Unknown,
        },
        resume: {
            input: Schema.Struct({ root: Schema.String }),
            output: Schema.Unknown,
        },
        loop: {
            input: Schema.Struct({ root: Schema.String }),
            output: Schema.Unknown,
        },
        restartLoop: {
            input: Schema.Struct({
                root: Schema.String,
                expectedSession: Schema.optional(Schema.String),
                parent: Schema.optional(Schema.String),
            }),
            output: Schema.Unknown,
        },
    },
})

export type FleetGuiCallInput = {
    root: string
    method: string
    params?: Record<string, unknown>
}

export type FleetGuiTickInput = {
    root: string
    force?: boolean
    parent?: string
}

type BridgeContext = {
    serverEndpoints: {
        get(id: string): { url: string; headers: Readonly<Record<string, string>> } | undefined
    }
}

/** Narrow HTTP/timer port at the OpenCode sidecar boundary. */
export type BridgeHttp = {
    fetch(url: URL, init?: RequestInit): Promise<Response>
    sleep(ms: number): Promise<void>
}

function delay(ms: number): Promise<void> {
    return new Promise((resolve) => setTimeout(resolve, ms))
}

/** Default adapter wired by the GUI entry point to the platform fetch and timers. */
export const bridgeHttp: BridgeHttp = {
    fetch: globalThis.fetch.bind(globalThis),
    sleep: delay,
}

export async function callServer(
    ctx: BridgeContext,
    root: string,
    path: "ensure" | "call" | "tick" | "pause" | "resume" | "loop" | "restart_loop" | "gui_log",
    input: Record<string, unknown>,
    http: BridgeHttp = bridgeHttp,
): Promise<unknown> {
    const endpoint = await waitForEndpoint(ctx, http)
    const url = new URL(`/api/rpc/oc-fleet/${path}`, endpoint.url)
    url.searchParams.set("location[directory]", root)

    const response = await http.fetch(url, {
        method: "POST",
        headers: {
            ...endpoint.headers,
            "content-type": "application/json",
        },
        body: JSON.stringify({ input: { root, ...input } }),
    })

    const text = await response.text()
    let payload: unknown
    try {
        payload = text.length > 0 ? JSON.parse(text) : null
    } catch {
        throw new Error(`OpenCode server returned a non-JSON response (${response.status})`)
    }

    if (!response.ok) {
        throw new Error(describeServerFailure(readError(payload), path, input.method, response.status))
    }
    if (typeof payload !== "object" || payload === null || !("output" in payload)) {
        throw new Error("OpenCode server response did not include output")
    }

    return payload.output
}

export async function clearInbox(
    ctx: BridgeContext,
    sessionID: string,
    http: BridgeHttp = bridgeHttp,
): Promise<number> {
    const endpoint = await waitForEndpoint(ctx, http)
    const listURL = new URL(`/api/session/${encodeURIComponent(sessionID)}/inbox`, endpoint.url)
    const response = await http.fetch(listURL, { headers: endpoint.headers })
    if (!response.ok) {
        throw new Error(`OpenCode inbox request failed (${response.status})`)
    }
    const payload = (await response.json()) as {
        data?: Array<{ id?: string; type?: string; payload?: { text?: string } }>
    }
    const items = payload.data ?? []
    const ticks = items.filter(
        (item): item is { id: string; type?: string; payload?: { text?: string } } =>
            typeof item.id === "string" &&
            item.type === "user" &&
            (item.payload?.text?.trim() === TICK_PROMPT || item.payload?.text?.trim() === FORCE_TICK_PROMPT),
    )
    await Promise.all(
        ticks.map(async (item) => {
            const cancelURL = new URL(
                `/api/session/${encodeURIComponent(sessionID)}/inbox/${encodeURIComponent(item.id)}`,
                endpoint.url,
            )
            const cancelled = await http.fetch(cancelURL, {
                method: "DELETE",
                headers: endpoint.headers,
            })
            if (!cancelled.ok && cancelled.status !== 404) {
                throw new Error(`OpenCode inbox cancel failed (${cancelled.status})`)
            }
        }),
    )
    return ticks.length
}

async function waitForEndpoint(
    ctx: BridgeContext,
    http: BridgeHttp,
): Promise<{ url: string; headers: Readonly<Record<string, string>> }> {
    for (let attempt = 0; attempt < 20; attempt += 1) {
        const endpoint = ctx.serverEndpoints.get("sidecar")
        if (endpoint) return endpoint
        await http.sleep(100)
    }

    throw new Error("OpenCode's local server is not ready. Try again in a moment.")
}

/** Host text that says nothing about the cause; it replaces the engine's real error on the wire. */
const GENERIC_HOST_ERRORS = new Set(["rpc call failed", "internal server error", "internal error"])

/**
 * Turn a failed server RPC into a message that names what failed. The host
 * reduces a throwing handler to a generic string, so the real engine reason is
 * only in the plugin log under the rpc_failed event; say so instead of
 * showing the bare generic text.
 */
export function describeServerFailure(
    reported: string | undefined,
    path: string,
    method: unknown,
    status: number,
): string {
    const target = typeof method === "string" && method.length > 0 ? `${path} ${method}` : path
    if (reported === undefined) return `OpenCode server request failed (${status})`
    if (!GENERIC_HOST_ERRORS.has(reported.trim().toLowerCase())) return reported
    return `fleet ${target} failed (HTTP ${status}, host gave no reason); see plugin.engine.rpc_failed in the log`
}

function readError(payload: unknown): string | undefined {
    if (typeof payload !== "object" || payload === null) return undefined
    if ("error" in payload && typeof payload.error === "object" && payload.error !== null) {
        const error = payload.error as { message?: unknown }
        if (typeof error.message === "string") return error.message
    }
    if ("message" in payload && typeof payload.message === "string") return payload.message
    return undefined
}
