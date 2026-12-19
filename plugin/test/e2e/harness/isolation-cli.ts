/** Small shared helper for the guest-side executables. */

import { realpathSync } from "node:fs"
import { fileURLToPath, pathToFileURL } from "node:url"

/**
 * Reports whether a module URL is the program the interpreter was invoked with.
 *
 * Both sides are resolved to their physical location before comparing, so an
 * invocation through a symlinked or aliased parent (for example a macOS guest
 * where `/tmp` resolves to `/private/tmp`) still matches the module URL Node
 * loaded. A non-file module URL or a missing entry point reports false.
 */
export function isDirectInvocation(moduleUrl: string, entry: string | undefined): boolean {
    if (entry === undefined) return false
    try {
        const entryPath = realpathSync(entry)
        const modulePath = realpathSync(fileURLToPath(moduleUrl))
        return pathToFileURL(entryPath).href === pathToFileURL(modulePath).href
    } catch {
        return false
    }
}
