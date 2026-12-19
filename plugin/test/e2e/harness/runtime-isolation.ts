/**
 * Runtime attestation for the real UI test suites.
 *
 * The isolation marker in `OC_FLEET_UI_ISOLATION` only names the intended
 * environment; it is not proof that the current process really runs there. A
 * developer shell can export the same variable by accident, so the guard also
 * requires a kernel-reported virtualization signal (the operating system says
 * this process runs inside a hypervisor), verifies a run-scoped attestation
 * file that the disposable VM runner writes inside the guest, and, for the CI
 * equivalent, the provider facts of a GitHub-hosted ephemeral runner.
 *
 * The kernel signal is deliberately independent of the caller's environment
 * and files: an exported marker, a hand-written proof file, and even a copied
 * GitHub environment alone never authorize a launch. A proof remains
 * caller-writable, so this is an accidental-execution guard rather than a
 * cryptographic trust boundary against a determined local attacker.
 *
 * Paths are compared by their physical canonical form so macOS aliases such as
 * `/tmp` -> `/private/tmp` do not make a real guest working directory look
 * outside its own attested repository. The file and the runtime facts are read
 * through owned ports so the verifier can be unit tested without touching the
 * host filesystem.
 */

import { execFileSync } from "node:child_process"
import { existsSync, lstatSync, readFileSync, realpathSync } from "node:fs"
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path"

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

/**
 * Owned port over the kernel's virtualization report. Production reads it
 * from the operating system; tests inject a fake so both isolated and bare
 * metal runtimes are covered deterministically.
 */
export type IsolationRuntimeProbe = {
    /** Returns a hypervisor name when the kernel reports a virtual machine, or null. */
    virtualization(): string | null
}

/** Runtime facts the verifier checks against the attestation. */
export type IsolationRuntime = {
    env: Record<string, string | undefined>
    cwd: string
    readProof: IsolationProofReader
    probe: IsolationRuntimeProbe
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

/**
 * Reads an operating-system fact, treating an absent or unreadable file as an
 * absent fact. Linux virtualization detection uses this adapter.
 */
export function readSystemFile(path: string): string | undefined {
    try {
        return readFileSync(path, "utf8")
    } catch {
        return undefined
    }
}

/**
 * Reads `kern.hv_vmm_present` from the macOS kernel. The sysctl executable is
 * injectable so the state-based unit test can exercise both the virtualized
 * and bare-metal answers with a temporary fixture instead of the real host.
 */
export function readMacVirtualization(sysctl: string = "/usr/sbin/sysctl"): string | null {
    try {
        const value = execFileSync(sysctl, ["-n", "kern.hv_vmm_present"], { encoding: "utf8" }).trim()
        return value === "1" ? "hypervisor" : null
    } catch {
        return null
    }
}

/**
 * Detects a virtualized kernel from operating-system facts. No caller-owned
 * environment variable or file participates, so a self-issued marker cannot
 * satisfy this check.
 */
export function detectVirtualization(
    platform: NodeJS.Platform,
    readFile: (path: string) => string | undefined,
    readMac: () => string | null,
): string | null {
    if (platform === "darwin") return readMac()
    if (platform !== "linux") return null
    const product = readFile("/sys/class/dmi/id/product_name")?.trim().toLowerCase() ?? ""
    const vendors = ["parallels", "qemu", "vmware", "virtualbox", "kvm", "google compute", "virtual machine"]
    const vendor = vendors.find((name) => product.includes(name))
    if (vendor) return `dmi:${vendor}`
    const hypervisorType = readFile("/sys/hypervisor/type")?.trim()
    if (hypervisorType) return hypervisorType
    const cpuinfo = readFile("/proc/cpuinfo") ?? ""
    if (/(^|\s)hypervisor(\s|$)/m.test(cpuinfo)) return "hypervisor"
    return null
}

/** The production probe wired by the launch composition roots. */
export function currentSystemVirtualization(): string | null {
    return detectVirtualization(process.platform, readSystemFile, readMacVirtualization)
}

export const systemVirtualizationProbe: IsolationRuntimeProbe = {
    virtualization: currentSystemVirtualization,
}

/**
 * Canonicalizes a path for containment checks. Existing paths go through the
 * OS resolver so a symlinked ancestor (for example macOS `/tmp`) compares as
 * its physical location. A path that does not exist yet is anchored to its
 * nearest existing ancestor, so synthetic and repository-relative inputs keep
 * the same physical base instead of falling back to a lexical alias.
 */
export function canonicalPath(path: string): string {
    const absolute = resolve(path)
    const suffix: string[] = []
    let existing = absolute
    while (!existsSync(existing)) {
        suffix.unshift(basename(existing))
        existing = dirname(existing)
    }
    const physical = realpathSync.native(existing)
    return suffix.length === 0 ? physical : join(physical, ...suffix)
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
    const nested = relative(canonicalPath(parent), canonicalPath(child))
    return nested === "" || (!nested.startsWith(`..${sep}`) && nested !== ".." && !isAbsolute(nested))
}

/**
 * Builds the verifier at a composition root. The marker selects the runtime
 * facts: every marker requires the kernel virtualization signal, `vm` also
 * requires the guest attestation and a working directory under the attested
 * guest copy, while `ci` additionally requires the provider facts of a
 * disposable GitHub-hosted runner and a proof stored under its temp root.
 */
export function createRuntimeIsolationVerifier(runtime: IsolationRuntime): IsolationVerifier {
    return {
        verify(marker) {
            const { env, cwd, probe } = runtime
            const virtualization = probe.virtualization()
            if (!virtualization) {
                return "the operating system does not report a virtualized kernel; a self-issued isolation marker is not proof"
            }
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
                if (!env.GITHUB_WORKSPACE || canonicalPath(env.GITHUB_WORKSPACE) !== canonicalPath(proof.repo)) {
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
