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
export function loopRestartToast(reply: LoopRestartReply): { text: string; variant: RestartToastVariant } {
    const next = reply.next_step ? ` ${reply.next_step}` : ""
    switch (reply.action) {
        case "restarted": {
            const text = `Loop restarted. New session ${reply.session ?? "unknown"}.`
            return reply.retirement_failed
                ? { text: `${text} The old session could not be retired.${next}`, variant: "default" }
                : { text, variant: "success" }
        }
        case "already_replaced":
            return { text: `Loop already replaced. Live session ${reply.session ?? "unknown"}.`, variant: "default" }
        case "busy":
            return { text: `Another loop operation is running.${next}`, variant: "default" }
        case "no_session":
            return { text: `No live loop session.${next}`, variant: "default" }
        default:
            return {
                text: `Loop restart failed: ${reply.error ?? reply.action ?? "unknown error"}.${next}`,
                variant: "error",
            }
    }
}
