import { Rpc } from "@opencode/plugin/rpc"
import { LOG_ATTR_PROPERTIES, LOG_EVENT_CODES, LOG_LEVELS, LOG_OUTCOMES } from "./log-catalog.generated.ts"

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

const logRecordSchema = {
    type: "object",
    properties: {
        event: { type: "string", enum: [...LOG_EVENT_CODES] },
        level: { type: "string", enum: [...LOG_LEVELS] },
        outcome: { type: "string", enum: [...LOG_OUTCOMES] },
        dur_us: { type: "integer", minimum: 0 },
        corr: { type: "string", pattern: "^(?!0{32})[0-9a-f]{32}$" },
        span: { type: "string", pattern: "^(?!0{16})[0-9a-f]{16}$" },
        parent: { type: "string", pattern: "^(?!0{16})[0-9a-f]{16}$" },
        task: { type: "string", pattern: "^[A-Za-z0-9._-]{1,32}$" },
        session: { type: "string", pattern: "^[A-Za-z0-9._:-]{1,64}$" },
        attrs: {
            type: "object",
            properties: LOG_ATTR_PROPERTIES,
            additionalProperties: false,
        },
    },
    required: ["event", "attrs"],
    additionalProperties: false,
} as const

const logBatchInput = {
    type: "object",
    properties: {
        root: { type: "string" },
        records: {
            type: "array",
            maxItems: 64,
            items: logRecordSchema,
        },
    },
    required: ["root", "records"],
    additionalProperties: false,
} as const

const logBatchOutput = {
    type: "object",
    properties: {
        accepted: { type: "integer", minimum: 0, maximum: 64 },
    },
    required: ["accepted"],
    additionalProperties: false,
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
        gui_log: {
            input: logBatchInput,
            output: logBatchOutput,
        },
        tui_log: {
            input: logBatchInput,
            output: logBatchOutput,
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
                    paused_reason: { type: "string" },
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
                    last_tick_error: { type: "string" },
                    state: { type: "string" },
                    sessions: { type: "array", items: { type: "string" } },
                },
                required: ["paused", "state", "sessions"],
                additionalProperties: false,
            },
        },
        restart_loop: {
            input: {
                type: "object",
                properties: {
                    root: { type: "string" },
                    expected_session: { type: "string" },
                    release_pending_create: { type: "string" },
                    confirm_host_restarted: { type: "boolean" },
                    parent: { type: "string" },
                },
                additionalProperties: false,
            },
            output: {
                type: "object",
                properties: {
                    ok: { type: "boolean" },
                    action: { type: "string" },
                    session: { type: "string" },
                    previous_session: { type: "string" },
                    paused: { type: "boolean" },
                    retirement_failed: { type: "boolean" },
                    error: { type: "string" },
                    next_step: { type: "string" },
                },
                required: ["ok", "action", "next_step"],
                additionalProperties: true,
            },
        },
    },
    events: {
        changed: {
            schema: anyObject,
        },
    },
})

export interface FleetCallInput {
    method: string
    params?: Record<string, unknown>
}
