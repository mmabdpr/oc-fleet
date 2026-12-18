/** OSC markers used to synchronize test input with a rendered TUI frame. */

export const SYNC_REQUEST = "\x1b]777;oc-fleet-sync\x07"
export const SYNC_ACK = "\x1b]777;oc-fleet-ack\x07"

export type SyncScan = {
    output: string
    acks: number
    pending: string
}

/**
 * Strip frame acknowledgments from a PTY output chunk, retaining a trailing
 * prefix that may be completed by the next chunk.
 */
export function scanSyncOutput(input: string): SyncScan {
    let rest = input
    let output = ""
    let acks = 0
    for (;;) {
        const index = rest.indexOf(SYNC_ACK)
        if (index === -1) break
        output += rest.slice(0, index)
        rest = rest.slice(index + SYNC_ACK.length)
        acks += 1
    }
    let pendingLength = 0
    for (let length = Math.min(rest.length, SYNC_ACK.length - 1); length > 0; length -= 1) {
        if (SYNC_ACK.startsWith(rest.slice(rest.length - length))) {
            pendingLength = length
            break
        }
    }
    output += rest.slice(0, rest.length - pendingLength)
    return { output, acks, pending: rest.slice(rest.length - pendingLength) }
}
