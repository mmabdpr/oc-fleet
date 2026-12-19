/** Small shared helper for the guest-side executables. */

import { pathToFileURL } from "node:url"

/**
 * Reports whether a module URL is the program the interpreter was invoked with.
 * Keeping the check in one tested function means the agent and probe files do
 * not carry an untested import-time branch.
 */
export function isDirectInvocation(moduleUrl: string, entry: string | undefined): boolean {
    if (entry === undefined) return false
    return pathToFileURL(entry).href === moduleUrl
}
