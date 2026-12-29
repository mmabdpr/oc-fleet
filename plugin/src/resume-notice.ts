import { publicText } from "./public-copy.ts"

/** The user-facing outcome of a resume request. */
export interface ResumeNotice {
    readonly message: string
    readonly variant: "success" | "warning"
}

/**
 * Describe a resume result. Resuming only clears the manual pause marker, so
 * auto-ticks may still be paused by the peak-hour schedule; the engine reports
 * that effective state and the notice must not claim ticks resumed then.
 */
export function resumeNotice(result: unknown, resumedMessage: string): ResumeNotice {
    const effective = typeof result === "object" && result !== null ? (result as Record<string, unknown>) : {}
    if (effective.paused !== true) {
        return { message: resumedMessage, variant: "success" }
    }
    const reason = typeof effective.paused_reason === "string" ? publicText(effective.paused_reason, "") : ""
    return {
        message: reason
            ? `Manual pause cleared. Auto-ticks remain paused: ${reason}`
            : "Manual pause cleared. Auto-ticks remain paused.",
        variant: "warning",
    }
}
