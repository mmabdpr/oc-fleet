export type BoardRootProbeFailure = "missing" | "unreadable" | "failed"

export type BoardRootProbeResult<T> = { ok: true; value: T } | { ok: false; reason: BoardRootProbeFailure }

/** Git worktree identity observed for a resolved directory. */
export interface GitIdentity {
    topLevel: string
    commonDir: string
}

/** Read-only filesystem and Git probes injected into the root policy. */
export interface BoardRootProbe {
    realPath(path: string): Promise<BoardRootProbeResult<string>>
    gitIdentity(path: string): Promise<BoardRootProbeResult<GitIdentity | null>>
    hasBoard(root: string): Promise<BoardRootProbeResult<boolean>>
}

/** Location reported by the host for a setup or session. */
export interface BoardRootLocation {
    directory?: string | null
    /** Host hint only; the resolved directory and Git linkage are authoritative. */
    canonical?: string | null
}

export type BoardRootFailureReason =
    "missing_location" | "unreadable_location" | "ambiguous_location" | "managed_without_linkage" | "probe_failed"

export type BoardRootResolution =
    { ok: true; root: string; worktree: boolean } | { ok: false; reason: BoardRootFailureReason }

/** Read-only query that maps a location to its board root. */
export interface BoardRootQuery {
    resolve(location: BoardRootLocation): Promise<BoardRootResolution>
}

type PathShape = {
    prefix: string
    separator: "/" | "\\"
    parts: string[]
}

const PROBE_FAILURE_REASON: Record<BoardRootProbeFailure, BoardRootFailureReason> = {
    missing: "missing_location",
    unreadable: "unreadable_location",
    failed: "probe_failed",
}

function isAbsolutePath(value: string): boolean {
    return value.startsWith("/") || value.startsWith("\\\\") || /^[A-Za-z]:[\\/]/.test(value)
}

function absoluteShape(value: string): PathShape {
    if (value.startsWith("\\\\") || value.startsWith("//")) {
        return {
            prefix: "\\\\",
            separator: "\\",
            parts: value
                .slice(2)
                .split(/[\\/]+/)
                .filter((part) => part.length > 0),
        }
    }
    if (value.startsWith("/")) {
        return {
            prefix: "/",
            separator: "/",
            parts: value
                .slice(1)
                .split("/")
                .filter((part) => part.length > 0),
        }
    }
    const drive = value[0].toUpperCase()
    return {
        prefix: `${drive}:\\`,
        separator: "\\",
        parts: value
            .slice(3)
            .split(/[\\/]+/)
            .filter((part) => part.length > 0),
    }
}

function formatShape(shape: PathShape): string {
    if (shape.prefix === "/") {
        return `/${shape.parts.join("/")}`
    }
    if (shape.prefix === "\\\\") {
        return `\\\\${shape.parts.join("\\")}`
    }
    return `${shape.prefix}${shape.parts.join(shape.separator)}`
}

function normalizePath(value: string): string {
    return formatShape(absoluteShape(value))
}

function parentPath(value: string): string {
    const shape = absoluteShape(value)
    return formatShape({ ...shape, parts: shape.parts.slice(0, -1) })
}

function baseName(value: string): string {
    const parts = absoluteShape(value).parts
    return parts[parts.length - 1]
}

function isSameOrDescendant(path: string, ancestor: string): boolean {
    const pathShape = absoluteShape(path)
    const ancestorShape = absoluteShape(ancestor)
    if (pathShape.prefix !== ancestorShape.prefix) {
        return false
    }
    if (ancestorShape.parts.length > pathShape.parts.length) {
        return false
    }
    return ancestorShape.parts.every((part, index) => pathShape.parts[index] === part)
}

function managedWorktreeBase(value: string): string | undefined {
    const shape = absoluteShape(value)
    for (let index = shape.parts.length - 3; index >= 0; index -= 1) {
        if (shape.parts[index] === ".fleet" && shape.parts[index + 1] === "worktrees") {
            return formatShape({ ...shape, parts: shape.parts.slice(0, index + 3) })
        }
    }
    return undefined
}

function validIdentity(identity: GitIdentity): boolean {
    return (
        typeof identity.topLevel === "string" &&
        typeof identity.commonDir === "string" &&
        isAbsolutePath(identity.topLevel) &&
        isAbsolutePath(identity.commonDir)
    )
}

/**
 * Build the board root policy over read-only probes. A location is resolved
 * through its real path and Git linkage; linked worktrees and subdirectories
 * map to the main checkout only when that checkout has a board. Managed
 * worktree paths without valid linkage fail closed, and ordinary non-Fleet
 * directories keep their own directory and uninitialized behavior.
 */
export function createBoardRootQuery(probe: BoardRootProbe): BoardRootQuery {
    return {
        async resolve(location) {
            const raw = typeof location.directory === "string" ? location.directory.trim() : ""
            if (raw.length === 0) {
                return { ok: false, reason: "missing_location" }
            }
            if (!isAbsolutePath(raw)) {
                return { ok: false, reason: "ambiguous_location" }
            }
            const real = await probe.realPath(raw)
            if (!real.ok) {
                return { ok: false, reason: PROBE_FAILURE_REASON[real.reason] }
            }
            const value = real.value.trim()
            if (!isAbsolutePath(value)) {
                return { ok: false, reason: "probe_failed" }
            }
            const directory = normalizePath(value)
            const managedBase = managedWorktreeBase(directory)
            const managed = managedBase !== undefined
            const identityResult = await probe.gitIdentity(directory)
            if (!identityResult.ok) {
                return { ok: false, reason: "probe_failed" }
            }
            const identity = identityResult.value
            if (identity === null) {
                if (managed) {
                    return { ok: false, reason: "managed_without_linkage" }
                }
                return { ok: true, root: directory, worktree: false }
            }
            if (!validIdentity(identity)) {
                return { ok: false, reason: "ambiguous_location" }
            }
            const topLevel = normalizePath(identity.topLevel.trim())
            const commonDir = normalizePath(identity.commonDir.trim())
            if (!isSameOrDescendant(directory, topLevel)) {
                return { ok: false, reason: "ambiguous_location" }
            }
            if (managedBase !== undefined && !isSameOrDescendant(topLevel, managedBase)) {
                return { ok: false, reason: "managed_without_linkage" }
            }
            const mainRoot = baseName(commonDir) === ".git" ? parentPath(commonDir) : undefined
            if (mainRoot === undefined) {
                if (managed) {
                    return { ok: false, reason: "managed_without_linkage" }
                }
                return { ok: true, root: directory, worktree: false }
            }
            const board = await probe.hasBoard(mainRoot)
            if (!board.ok) {
                return { ok: false, reason: "probe_failed" }
            }
            if (!board.value) {
                if (managed) {
                    return { ok: false, reason: "managed_without_linkage" }
                }
                return { ok: true, root: directory, worktree: false }
            }
            return { ok: true, root: mainRoot, worktree: topLevel !== mainRoot }
        },
    }
}

/** Human-readable failure that never includes a path or session identifier. */
export function boardRootErrorMessage(reason: BoardRootFailureReason): string {
    return `board root is unavailable (${reason})`
}
