/**
 * Shared contract for the loop restart action. The GUI and the TUI board both
 * call the same restart reply shape and show the same toast text, so the
 * mapping lives here instead of in either front end.
 */

export type RestartToastVariant = "default" | "success" | "error"

/** Result of the loop restart contract (the `fleet_loop_restart` tool reply). */
export interface LoopRestartReply {
    ok?: boolean
    action?: string
    session?: string
    previous_session?: string
    paused?: boolean
    retirement_failed?: boolean
    error?: string
    next_step?: string
}

/** Pure mapping from a restart reply to the toast the board shows. */
export function loopRestartToast(reply: LoopRestartReply): { text: string; variant: RestartToastVariant }
export function loopRestartToast(reply: LoopRestartReply | null): { text: string; variant: RestartToastVariant } {
    const source = reply ?? {}
    switch (source.action) {
        case "restarted":
            return source.retirement_failed
                ? {
                      text: "Fleet loop restarted. The previous Fleet loop could not be retired. Retire it manually.",
                      variant: "default",
                  }
                : { text: "Fleet loop restarted.", variant: "success" }
        case "already_replaced":
            return { text: "The Fleet loop has already been replaced.", variant: "default" }
        case "busy":
            return { text: "Another Fleet loop operation is running. Try again shortly.", variant: "default" }
        case "no_session":
            return { text: "No live Fleet loop. Run a tick to start one.", variant: "default" }
        case "config-error":
            return {
                text: "Fleet loop restart failed. Check the Fleet loop model configuration.",
                variant: "error",
            }
        default:
            return { text: "Fleet loop restart failed.", variant: "error" }
    }
}
