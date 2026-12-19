/**
 * Runtime attestation for the real UI test suites.
 *
 * The isolation marker in `OC_FLEET_UI_ISOLATION` only names the intended
 * environment; it is not proof that the current process really runs there. A
 * developer shell can export the same variable by accident, so the guard also
 * verifies a run-scoped attestation file that the disposable VM runner writes
 * inside the guest, and, for the CI equivalent, the provider facts of a
 * GitHub-hosted ephemeral runner. The file and the runtime facts are read
 * through owned ports so the verifier can be unit tested without touching the
 * host filesystem.
 */

import { lstatSync, readFileSync } from "node:fs"
import { isAbsolute, relative, resolve, sep } from "node:path"

export type IsolationMarker = "vm" | "ci"

/** The only runtime environments the guard trusts after verification. */
export const ISOLATION_MARKERS: readonly IsolationMarker[] = ["vm", "ci"]

/** Names the runner-written attestation file for the current run. */
export const UI_ISOLATION_PROOF_ENV = "OC_FLEET_UI_ISOLATION_PROOF"

/** Names the run id that the attestation file and the verifier must agree on. */
export const UI_ISOLATION_RUN_ENV = "OC_FLEET_UI_ISOLATION_RUN"

/** Owned port over reading the runner's attestation file. */
export type IsolationProofReader = {
    /** Returns the file text for a regular file, or undefined otherwise. */
    read(path: string): string | undefined
}

/** Runtime facts the verifier checks against the attestation. */
export type IsolationRuntime = {
    env: Record<string, string | undefined>
    cwd: string
    readProof: IsolationProofReader
}

/**
 * The owned verifier port the launch guard depends on. It returns null when
 * the runtime is isolated and a short reason otherwise.
 */
export type IsolationVerifier = {
    verify(marker: IsolationMarker): string | null
}

type IsolationProof = {
    marker?: unknown
    run?: unknown
    repo?: unknown
}

/**
 * Production adapter for the attestation file port. A regular file is
 * required so a symlink cannot redirect verification to another file.
 */
export function readIsolationProofFile(path: string): string | undefined {
    try {
        const info = lstatSync(path)
        if (!info.isFile()) return undefined
        return readFileSync(path, "utf8")
    } catch {
        return undefined
    }
}

function parseProof(text: string): IsolationProof | undefined {
    let value: unknown
    try {
        value = JSON.parse(text)
    } catch {
        return undefined
    }
    if (typeof value !== "object" || value === null) return undefined
    return value
}

function isInside(child: string, parent: string): boolean {
    const nested = relative(resolve(parent), resolve(child))
    return nested === "" || (!nested.startsWith(`..${sep}`) && nested !== ".." && !isAbsolute(nested))
}

/**
 * Builds the verifier at a composition root. The marker selects the runtime
 * facts: `vm` requires the guest attestation and a working directory under the
 * attested guest copy, while `ci` additionally requires the provider facts of
 * a disposable GitHub-hosted runner and a proof stored under its temp root.
 */
export function createRuntimeIsolationVerifier(runtime: IsolationRuntime): IsolationVerifier {
    return {
        verify(marker) {
            const { env, cwd } = runtime
            const proofPath = env[UI_ISOLATION_PROOF_ENV]
            if (!proofPath) return `runtime isolation proof is missing (${UI_ISOLATION_PROOF_ENV})`
            if (!isAbsolute(proofPath)) return "runtime isolation proof path is not absolute"
            const proofText = runtime.readProof.read(proofPath)
            if (proofText === undefined) return "runtime isolation proof is missing or not a regular file"
            const proof = parseProof(proofText)
            if (!proof) return "runtime isolation proof is not valid JSON"
            if (proof.marker !== marker) return "runtime isolation proof names a different marker"
            const run = env[UI_ISOLATION_RUN_ENV]
            if (!run) return `runtime isolation proof has no expected run (${UI_ISOLATION_RUN_ENV})`
            if (proof.run !== run) return "runtime isolation proof names a different run"
            if (typeof proof.repo !== "string" || !isAbsolute(proof.repo)) {
                return "runtime isolation proof does not name an absolute repository"
            }
            if (!isInside(cwd, proof.repo)) return "the test process is not running inside the attested repository"
            if (marker === "ci") {
                if (env.CI !== "true" || env.GITHUB_ACTIONS !== "true" || env.RUNNER_ENVIRONMENT !== "github-hosted") {
                    return "the runtime is not a GitHub-hosted disposable runner"
                }
                if (env.GITHUB_RUN_ID !== run) return "runtime isolation proof does not match the GitHub run id"
                if (!env.GITHUB_WORKSPACE || resolve(env.GITHUB_WORKSPACE) !== resolve(proof.repo)) {
                    return "runtime isolation proof does not match GITHUB_WORKSPACE"
                }
                if (!env.RUNNER_TEMP || !isInside(proofPath, env.RUNNER_TEMP)) {
                    return "runtime isolation proof is not stored under RUNNER_TEMP"
                }
            }
            return null
        },
    }
}
