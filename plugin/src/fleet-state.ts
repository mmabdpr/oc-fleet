export type FleetRefreshTrigger = "initial" | "manual" | "timer" | "session"

/** True when the engine explicitly says this root has no initialized board. */
export function isFleetUninitialized(value: { initialized?: boolean } | null | undefined): boolean {
    return value?.initialized === false
}

/** Map engine errors and messages that mean "this workspace has no Fleet board". */
export function isFleetMissingError(value: unknown): boolean {
    const text = errorText(value)
        .toLowerCase()
        .replace(/[_/-]+/g, " ")
        .replace(/\s+/g, " ")
        .trim()
    if (!text) return false
    return (
        text.includes("not initialized") ||
        text.includes("fleet is not initialized") ||
        text.includes("no fleet board") ||
        text.includes("no board found") ||
        text.includes("no board exists") ||
        text.includes("board does not exist") ||
        text.includes("board is missing") ||
        text.includes("board not found") ||
        text.includes("no such table") ||
        text.includes("no such table: tasks")
    )
}

/**
 * Keep the silent poll from hammering a workspace that has no board. Manual
 * refresh (and a session/root change) may check again.
 */
export function shouldRefreshFleet(trigger: FleetRefreshTrigger, fleetMissing: boolean): boolean {
    return !fleetMissing || trigger !== "timer"
}

function errorText(value: unknown): string {
    if (typeof value === "string") return value
    if (value instanceof Error) return value.message
    if (typeof value === "object" && value !== null) {
        const record = value as Record<string, unknown>
        for (const key of ["message", "error", "reason", "detail", "code"]) {
            const item = record[key]
            if (typeof item === "string" && item.trim().length > 0) return item
        }
        try {
            return JSON.stringify(value)
        } catch {
            return ""
        }
    }
    if (typeof value === "bigint") return value.toString()
    if (typeof value === "symbol") return value.description ?? "symbol"
    return value === undefined || value === null ? "" : "[unserializable]"
}
