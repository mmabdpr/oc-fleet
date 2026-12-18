import { createHash } from "node:crypto"
import { readFile, readdir } from "node:fs/promises"
import { join, relative, sep } from "node:path"

export const REVIEW_NOTE_MIN_LENGTH = 12
export const REVIEW_MANIFEST_FILE = "review.json"

export type BaselineReviewEntry = {
    path: string
    sha256: string
}

export type BaselineReviewManifest = {
    version: number
    reviewed: boolean
    note: string
    entries: BaselineReviewEntry[]
}

/** Normalizes and validates the human review note attached to a baseline update. */
export function normalizeBaselineReviewNote(note: string | undefined): string {
    const normalized = (note ?? "").trim()
    if (normalized.length < REVIEW_NOTE_MIN_LENGTH) {
        throw new Error(
            `visual baseline updates require a review note of at least ${REVIEW_NOTE_MIN_LENGTH} characters`,
        )
    }
    return normalized
}

/** Hashes baseline file bytes so the reviewed manifest can detect any edit. */
export function hashBaselineBytes(data: string | Uint8Array): string {
    return createHash("sha256").update(data).digest("hex")
}

function sortEntries(entries: readonly BaselineReviewEntry[]): BaselineReviewEntry[] {
    return entries
        .map((entry) => ({ path: entry.path, sha256: entry.sha256 }))
        .sort((left, right) => left.path.localeCompare(right.path))
}

/**
 * Collects every baseline file under the visual baselines root, excluding the
 * review manifest itself. Paths are normalized to forward slashes for stable
 * manifests across platforms.
 */
export async function collectBaselineEntries(
    root: string,
    manifestFile = REVIEW_MANIFEST_FILE,
): Promise<BaselineReviewEntry[]> {
    const entries: BaselineReviewEntry[] = []
    async function visit(directory: string): Promise<void> {
        const children = await readdir(directory, { withFileTypes: true })
        for (const child of children) {
            const fullPath = join(directory, child.name)
            if (child.isDirectory()) {
                await visit(fullPath)
            } else if (child.isFile()) {
                const path = relative(root, fullPath).split(sep).join("/")
                if (path === manifestFile) continue
                entries.push({ path, sha256: hashBaselineBytes(await readFile(fullPath)) })
            }
        }
    }
    await visit(root)
    return sortEntries(entries)
}

/** Builds the reviewed baseline manifest from current file hashes and a review note. */
export function createReviewManifest(
    entries: readonly BaselineReviewEntry[],
    note: string | undefined,
): BaselineReviewManifest {
    return {
        version: 1,
        reviewed: true,
        note: normalizeBaselineReviewNote(note),
        entries: sortEntries(entries),
    }
}

/**
 * Detects unreviewed baseline changes: a malformed manifest, a missing baseline
 * file, an unexpected extra file, or a file whose checksum differs from the
 * reviewed manifest.
 */
export function diffReviewManifest(
    expected: BaselineReviewManifest,
    actualEntries: readonly BaselineReviewEntry[],
): string[] {
    const differences: string[] = []
    if (expected.version !== 1) {
        differences.push(`review manifest version differs: expected 1, got ${expected.version}`)
    }
    if (expected.reviewed !== true) {
        differences.push("review manifest is not marked reviewed")
    }
    if (expected.note.trim().length < REVIEW_NOTE_MIN_LENGTH) {
        differences.push(`review manifest note is shorter than ${REVIEW_NOTE_MIN_LENGTH} characters`)
    }
    const actual = sortEntries(actualEntries)
    const expectedByPath = new Map(sortEntries(expected.entries).map((entry) => [entry.path, entry]))
    const actualByPath = new Map(actual.map((entry) => [entry.path, entry]))
    for (const entry of sortEntries(expected.entries)) {
        const found = actualByPath.get(entry.path)
        if (!found) {
            differences.push(`missing reviewed baseline file: ${entry.path}`)
            continue
        }
        if (found.sha256 !== entry.sha256) {
            differences.push(`baseline hash mismatch for ${entry.path}: expected ${entry.sha256}, got ${found.sha256}`)
        }
    }
    for (const entry of actual) {
        if (!expectedByPath.has(entry.path)) {
            differences.push(`unreviewed baseline file: ${entry.path}`)
        }
    }
    return differences
}
