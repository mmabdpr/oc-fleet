import { Rpc } from "@opencode/plugin/rpc"

const rootOnly = {
    type: "object",
    properties: {
        root: { type: "string" },
    },
    additionalProperties: false,
} as const

const anyObject = {
    type: "object",
    properties: {},
    additionalProperties: true,
} as const

export const FleetRpc = Rpc.define({
    id: "oc-fleet",
    methods: {
        ping: {
            input: {
                type: "object",
                properties: {
                    root: { type: "string" },
                },
                additionalProperties: false,
            },
            output: {
                type: "object",
                properties: {
                    ok: { type: "boolean" },
                    root: { type: "string" },
                    initialized: { type: "boolean" },
                    version: { type: "string" },
                    protocol: { type: "number" },
                    engine: { type: "string" },
                    plugin_version: { type: "string" },
                    loading_log: { type: "string" },
                },
                required: ["ok", "root", "initialized"],
                additionalProperties: false,
            },
        },
        ensure: {
            input: {
                type: "object",
                properties: {
                    root: { type: "string" },
                },
                required: ["root"],
                additionalProperties: false,
            },
            output: {
                type: "object",
                properties: {
                    ok: { type: "boolean" },
                    root: { type: "string" },
                    initialized: { type: "boolean" },
                    version: { type: "string" },
                    protocol: { type: "number" },
                    restarted: { type: "boolean" },
                    plugin_version: { type: "string" },
                    loading_log: { type: "string" },
                },
                required: ["ok", "root", "initialized", "version", "protocol", "restarted"],
                additionalProperties: false,
            },
        },
        call: {
            input: {
                type: "object",
                properties: {
                    root: { type: "string" },
                    method: { type: "string" },
                    params: { type: "object", additionalProperties: true },
                },
                required: ["method"],
                additionalProperties: false,
            },
            output: {
                type: "object",
                properties: {
                    result: {},
                },
                required: ["result"],
                additionalProperties: false,
            },
        },
        tick: {
            input: {
                type: "object",
                properties: {
                    root: { type: "string" },
                    force: { type: "boolean" },
                    parent: { type: "string" },
                },
                additionalProperties: false,
            },
            output: {
                type: "object",
                properties: {
                    started: { type: "boolean" },
                    reason: { type: "string" },
                    session: { type: "string" },
                },
                required: ["started"],
                additionalProperties: false,
            },
        },
        pause: {
            input: rootOnly,
            output: {
                type: "object",
                properties: {
                    paused: { type: "boolean" },
                    session: { type: "string" },
                },
                required: ["paused"],
                additionalProperties: false,
            },
        },
        resume: {
            input: rootOnly,
            output: {
                type: "object",
                properties: {
                    paused: { type: "boolean" },
                },
                required: ["paused"],
                additionalProperties: false,
            },
        },
        loop: {
            input: rootOnly,
            output: {
                type: "object",
                properties: {
                    paused: { type: "boolean" },
                    paused_reason: { type: "string" },
                    session: { type: "string" },
                    parent: { type: "string" },
                    title: { type: "string" },
                    running: { type: "boolean" },
                    ticks: { type: "integer" },
                    phase: { type: "string" },
                    waiting_for: { type: "string" },
                    next_tick_at: { type: "string" },
                    last_tick_at: { type: "string" },
                },
                required: ["paused"],
                additionalProperties: false,
            },
        },
    },
    events: {
        changed: {
            schema: anyObject,
        },
    },
})

export type FleetCallInput = {
    method: string
    params?: Record<string, unknown>
}
