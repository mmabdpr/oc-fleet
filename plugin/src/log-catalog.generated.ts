// Generated from spec/logging/catalog.v1.json by plugin/scripts/gen-log-catalog.mjs.
// Do not edit by hand; run `node scripts/gen-log-catalog.mjs` in plugin/ to refresh.

export const LOG_CATALOG_SCHEMA_VERSION = 1 as const

export const LOG_EVENT_CODES = [
    "logging.pipeline.start",
    "logging.pipeline.stop",
    "logging.write_probe",
    "logging.probe",
    "logging.pipeline.flush",
    "logging.pipeline.dropped",
    "logging.pipeline.filtered",
    "engine.host.start",
    "engine.host.stop",
    "engine.command.dispatch",
    "engine.query.dispatch",
    "engine.user.action",
    "engine.peak_hours.decision",
    "engine.loop.stall",
    "engine.request.rejected",
    "engine.request.received",
    "engine.request.started",
    "engine.request.finished",
    "engine.logging.fallback",
    "engine.config.reloaded",
    "engine.config.reload_rejected",
    "plugin.rpc.call",
    "plugin.engine.lifecycle",
    "plugin.engine.rpc_failed",
    "plugin.started",
    "plugin.tick",
    "plugin.port.call",
    "ui.action.invoke",
    "ui.view.open",
    "ui.error",
    "logging.ingress.dropped",
] as const

export type LogEventCode = (typeof LOG_EVENT_CODES)[number]

export const LOG_LEVELS = ["trace", "debug", "info", "warn", "error", "fatal"] as const

export type LogLevel = (typeof LOG_LEVELS)[number]

export const LOG_OUTCOMES = ["ok", "denied", "error", "timeout", "cancelled", "degraded"] as const

export type LogOutcome = (typeof LOG_OUTCOMES)[number]

export const LOG_ORIGINS = ["plugin", "gui", "tui"] as const

export type LogOrigin = (typeof LOG_ORIGINS)[number]

export const LOG_INGRESS_DROP_REASONS = [
    "no_engine",
    "no_capability",
    "queue_full",
    "engine_busy",
    "rejected",
    "transport_error",
    "store_unavailable",
] as const

export type LogIngressDropReason = (typeof LOG_INGRESS_DROP_REASONS)[number]

export type LogFieldKind = "number" | "boolean" | "text" | "token"

export interface LogFieldSchema {
    readonly name: string
    readonly kind: LogFieldKind
    readonly allowedValues?: readonly string[]
    readonly minimum?: number
    readonly maximum?: number
    readonly maxLength?: number
}

export interface LogEventSchema {
    readonly code: string
    readonly aliasOf?: string
    readonly defaultLevel: string
    readonly subsystem: string
    readonly allowedErrors: readonly string[]
    readonly outcomes: readonly string[]
    readonly fields: readonly LogFieldSchema[]
}

export const LOG_EVENTS: Readonly<Record<LogEventCode, LogEventSchema>> = {
    "logging.pipeline.start": {
        code: "logging.pipeline.start",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "process",
                kind: "text",
                allowedValues: ["plugin", "engine", "cli", "daemon", "tui", "gui", "collector"],
            },
        ],
    },
    "logging.pipeline.stop": {
        code: "logging.pipeline.stop",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "process",
                kind: "text",
                allowedValues: ["plugin", "engine", "cli", "daemon", "tui", "gui", "collector"],
            },
        ],
    },
    "logging.write_probe": {
        code: "logging.write_probe",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "process",
                kind: "text",
                allowedValues: ["plugin", "engine", "cli", "daemon", "tui", "gui", "collector"],
            },
        ],
    },
    "logging.probe": {
        code: "logging.probe",
        aliasOf: "logging.write_probe",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "process",
                kind: "text",
                allowedValues: ["plugin", "engine", "cli", "daemon", "tui", "gui", "collector"],
            },
        ],
    },
    "logging.pipeline.flush": {
        code: "logging.pipeline.flush",
        defaultLevel: "debug",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "count",
                kind: "number",
                minimum: 0,
            },
        ],
    },
    "logging.pipeline.dropped": {
        code: "logging.pipeline.dropped",
        defaultLevel: "warn",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "count",
                kind: "number",
                minimum: 0,
            },
            {
                name: "reason",
                kind: "text",
                allowedValues: [
                    "below_minimum_level",
                    "invalid_event",
                    "invalid_record",
                    "queue_full",
                    "queue_contention",
                    "sink_failure",
                    "sink_timeout",
                    "stopped",
                    "shutdown_abandoned",
                    "shutdown_in_flight",
                ],
            },
            {
                name: "level",
                kind: "text",
                allowedValues: ["trace", "debug", "info", "warn", "error", "fatal"],
            },
        ],
    },
    "logging.pipeline.filtered": {
        code: "logging.pipeline.filtered",
        defaultLevel: "debug",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "count",
                kind: "number",
                minimum: 0,
            },
            {
                name: "reason",
                kind: "text",
                allowedValues: [
                    "below_minimum_level",
                    "invalid_event",
                    "invalid_record",
                    "queue_full",
                    "queue_contention",
                    "sink_failure",
                    "sink_timeout",
                    "stopped",
                    "shutdown_abandoned",
                    "shutdown_in_flight",
                ],
            },
            {
                name: "level",
                kind: "text",
                allowedValues: ["trace", "debug", "info", "warn", "error", "fatal"],
            },
        ],
    },
    "engine.host.start": {
        code: "engine.host.start",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "protocol",
                kind: "number",
                minimum: 1,
                maximum: 1000,
            },
        ],
    },
    "engine.host.stop": {
        code: "engine.host.stop",
        defaultLevel: "info",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "protocol",
                kind: "number",
                minimum: 1,
                maximum: 1000,
            },
            {
                name: "uptime_ms",
                kind: "number",
                minimum: 0,
            },
        ],
    },
    "engine.command.dispatch": {
        code: "engine.command.dispatch",
        defaultLevel: "info",
        subsystem: "method",
        allowedErrors: ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
        outcomes: ["ok", "denied", "error", "timeout", "cancelled", "degraded"],
        fields: [
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "engine.query.dispatch": {
        code: "engine.query.dispatch",
        defaultLevel: "debug",
        subsystem: "method",
        allowedErrors: ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
        outcomes: ["ok", "denied", "error", "timeout", "cancelled", "degraded"],
        fields: [
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "engine.user.action": {
        code: "engine.user.action",
        aliasOf: "ui.action.invoke",
        defaultLevel: "info",
        subsystem: "method",
        allowedErrors: [],
        outcomes: ["ok", "denied", "error", "timeout", "cancelled", "degraded"],
        fields: [
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "engine.peak_hours.decision": {
        code: "engine.peak_hours.decision",
        defaultLevel: "info",
        subsystem: "method",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "state",
                kind: "text",
                allowedValues: ["paused", "running"],
            },
            {
                name: "window",
                kind: "token",
            },
        ],
    },
    "engine.loop.stall": {
        code: "engine.loop.stall",
        defaultLevel: "warn",
        subsystem: "method",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "action",
                kind: "text",
                allowedValues: ["restart", "outcome"],
            },
            {
                name: "state",
                kind: "text",
                allowedValues: ["disabled", "idle", "watching", "unknown", "stalled"],
            },
            {
                name: "threshold_minutes",
                kind: "number",
                minimum: 0,
            },
            {
                name: "silent_seconds",
                kind: "number",
                minimum: 0,
            },
            {
                name: "outcome",
                kind: "text",
                allowedValues: ["restarted", "already_replaced", "no_session", "config-error", "busy", "failed"],
            },
        ],
    },
    "engine.request.rejected": {
        code: "engine.request.rejected",
        defaultLevel: "warn",
        subsystem: "method",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "method",
                kind: "token",
            },
            {
                name: "reason",
                kind: "text",
                allowedValues: ["invalid_request", "invalid_params", "unknown_method", "engine_error"],
            },
        ],
    },
    "engine.request.received": {
        code: "engine.request.received",
        defaultLevel: "debug",
        subsystem: "method",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "request_id",
                kind: "token",
            },
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "engine.request.started": {
        code: "engine.request.started",
        defaultLevel: "debug",
        subsystem: "method",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "request_id",
                kind: "token",
            },
            {
                name: "method",
                kind: "token",
            },
            {
                name: "queue_wait_ms",
                kind: "number",
                minimum: 0,
            },
            {
                name: "busy_method",
                kind: "token",
            },
            {
                name: "busy_age_ms",
                kind: "number",
                minimum: 0,
            },
        ],
    },
    "engine.request.finished": {
        code: "engine.request.finished",
        defaultLevel: "debug",
        subsystem: "method",
        allowedErrors: ["invalid_request", "invalid_params", "unknown_method", "fleet_error", "internal_error"],
        outcomes: ["ok", "error"],
        fields: [
            {
                name: "request_id",
                kind: "token",
            },
            {
                name: "method",
                kind: "token",
            },
            {
                name: "queue_wait_ms",
                kind: "number",
                minimum: 0,
            },
            {
                name: "duration_ms",
                kind: "number",
                minimum: 0,
            },
        ],
    },
    "engine.logging.fallback": {
        code: "engine.logging.fallback",
        defaultLevel: "warn",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "reason",
                kind: "text",
                allowedValues: ["store_busy", "store_unavailable"],
            },
        ],
    },
    "engine.config.reloaded": {
        code: "engine.config.reloaded",
        defaultLevel: "info",
        subsystem: "storage",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "revision",
                kind: "number",
                minimum: 1,
                maximum: 1000000,
            },
        ],
    },
    "engine.config.reload_rejected": {
        code: "engine.config.reload_rejected",
        defaultLevel: "warn",
        subsystem: "storage",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "reason",
                kind: "text",
                allowedValues: ["invalid_config", "unreadable"],
            },
        ],
    },
    "plugin.rpc.call": {
        code: "plugin.rpc.call",
        defaultLevel: "info",
        subsystem: "rpc",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "plugin.engine.lifecycle": {
        code: "plugin.engine.lifecycle",
        defaultLevel: "info",
        subsystem: "transport",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "action",
                kind: "text",
                allowedValues: ["spawn", "ready", "exit", "restart", "stop"],
            },
        ],
    },
    "plugin.engine.rpc_failed": {
        code: "plugin.engine.rpc_failed",
        defaultLevel: "warn",
        subsystem: "transport",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "method",
                kind: "token",
            },
            {
                name: "duration_ms",
                kind: "number",
                minimum: 0,
            },
            {
                name: "error_class",
                kind: "text",
                allowedValues: ["timeout", "busy", "transport", "engine"],
            },
            {
                name: "attempt",
                kind: "number",
                minimum: 1,
                maximum: 10,
            },
            {
                name: "busy_method",
                kind: "token",
            },
            {
                name: "busy_age_ms",
                kind: "number",
                minimum: 0,
            },
        ],
    },
    "plugin.started": {
        code: "plugin.started",
        defaultLevel: "info",
        subsystem: "transport",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "plugin_version",
                kind: "token",
            },
        ],
    },
    "plugin.tick": {
        code: "plugin.tick",
        defaultLevel: "info",
        subsystem: "rpc",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "action",
                kind: "text",
                allowedValues: ["tick", "claim", "release", "skip", "dead_owner_requeued", "dead_owner_blocked"],
            },
        ],
    },
    "plugin.port.call": {
        code: "plugin.port.call",
        defaultLevel: "trace",
        subsystem: "transport",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "port",
                kind: "token",
            },
            {
                name: "method",
                kind: "token",
            },
        ],
    },
    "ui.action.invoke": {
        code: "ui.action.invoke",
        defaultLevel: "info",
        subsystem: "ui",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "action",
                kind: "token",
            },
        ],
    },
    "ui.view.open": {
        code: "ui.view.open",
        defaultLevel: "info",
        subsystem: "ui",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "view",
                kind: "token",
            },
        ],
    },
    "ui.error": {
        code: "ui.error",
        defaultLevel: "error",
        subsystem: "ui",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "operation",
                kind: "token",
            },
            {
                name: "code",
                kind: "token",
            },
        ],
    },
    "logging.ingress.dropped": {
        code: "logging.ingress.dropped",
        defaultLevel: "warn",
        subsystem: "logging",
        allowedErrors: [],
        outcomes: [],
        fields: [
            {
                name: "origin",
                kind: "text",
                allowedValues: ["plugin", "gui", "tui"],
            },
            {
                name: "reason",
                kind: "text",
                allowedValues: [
                    "no_engine",
                    "no_capability",
                    "queue_full",
                    "engine_busy",
                    "rejected",
                    "transport_error",
                    "store_unavailable",
                ],
            },
            {
                name: "count",
                kind: "number",
                minimum: 0,
            },
        ],
    },
}

export const LOG_ATTR_PROPERTIES: Readonly<Record<string, Record<string, unknown>>> = {
    process: {
        type: "string",
        enum: ["plugin", "engine", "cli", "daemon", "tui", "gui", "collector"],
    },
    count: {
        type: "integer",
        minimum: 0,
    },
    reason: {
        type: "string",
        enum: [
            "below_minimum_level",
            "invalid_event",
            "invalid_record",
            "queue_full",
            "queue_contention",
            "sink_failure",
            "sink_timeout",
            "stopped",
            "shutdown_abandoned",
            "shutdown_in_flight",
            "invalid_request",
            "invalid_params",
            "unknown_method",
            "engine_error",
            "store_busy",
            "store_unavailable",
            "invalid_config",
            "unreadable",
            "no_engine",
            "no_capability",
            "engine_busy",
            "rejected",
            "transport_error",
        ],
    },
    level: {
        type: "string",
        enum: ["trace", "debug", "info", "warn", "error", "fatal"],
    },
    protocol: {
        type: "integer",
        minimum: 1,
        maximum: 1000,
    },
    uptime_ms: {
        type: "integer",
        minimum: 0,
    },
    method: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    state: {
        type: "string",
        enum: ["paused", "running", "disabled", "idle", "watching", "unknown", "stalled"],
    },
    window: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    action: {
        anyOf: [
            {
                type: "string",
                enum: [
                    "restart",
                    "outcome",
                    "spawn",
                    "ready",
                    "exit",
                    "stop",
                    "tick",
                    "claim",
                    "release",
                    "skip",
                    "dead_owner_requeued",
                    "dead_owner_blocked",
                ],
            },
            {
                type: "string",
                pattern: "^[a-z0-9][a-z0-9_.:-]*$",
                maxLength: 64,
            },
        ],
    },
    threshold_minutes: {
        type: "integer",
        minimum: 0,
    },
    silent_seconds: {
        type: "integer",
        minimum: 0,
    },
    outcome: {
        type: "string",
        enum: ["restarted", "already_replaced", "no_session", "config-error", "busy", "failed"],
    },
    request_id: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    queue_wait_ms: {
        type: "integer",
        minimum: 0,
    },
    busy_method: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    busy_age_ms: {
        type: "integer",
        minimum: 0,
    },
    duration_ms: {
        type: "integer",
        minimum: 0,
    },
    revision: {
        type: "integer",
        minimum: 1,
        maximum: 1000000,
    },
    error_class: {
        type: "string",
        enum: ["timeout", "busy", "transport", "engine"],
    },
    attempt: {
        type: "integer",
        minimum: 1,
        maximum: 10,
    },
    plugin_version: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    port: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    view: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    operation: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
    code: {
        type: "string",
        pattern: "^[a-z0-9][a-z0-9_.:-]*$",
        maxLength: 64,
    },
}
