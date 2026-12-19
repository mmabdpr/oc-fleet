/**
 * Runtime attestation for the real UI test suites.
 *
 * The isolation marker in `OC_FLEET_UI_ISOLATION` only names the intended
 * environment; it is not proof that the current process really runs there. The
 * guard therefore requires a live, runner-owned isolation channel whose Unix
 * socket is owned by root in a directory the non-root test user cannot write,
 * plus a run-scoped nonce handshake and a kernel-reported virtualization
 * signal. The disposable VM runner starts that channel as root inside the
 * guest; it passes a fresh nonce only in the handshake, so a marker file,
 * environment variable, or self-issued proof cannot authorize a launch on a
 * persistent virtualized workstation.
 *
 * The CI path additionally checks the provider facts of a GitHub-hosted
 * disposable runner. Those environment variables are caller-writable, so they
 * are defense in depth, not the binding: the live channel is required for both
 * markers.
 *
 * Paths are compared by their physical canonical form so macOS aliases such as
 * `/tmp` -> `/private/tmp` do not make a real guest working directory look
 * outside its own attested repository.
 */

import { execFileSync } from "node:child_process"
import { randomBytes } from "node:crypto"
import { existsSync, readFileSync, realpathSync } from "node:fs"
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path"

import { type IsolationChannel } from "./isolation-channel.ts"

export type IsolationMarker = "vm" | "ci"

/** The only runtime environments the guard trusts after verification. */
export const ISOLATION_MARKERS: readonly IsolationMarker[] = ["vm", "ci"]

/** Names the runner-owned Unix socket for the current run. */
export const UI_ISOLATION_CHANNEL_ENV = "OC_FLEET_UI_ISOLATION_CHANNEL"

/** Names the run id that the channel and the verifier must agree on. */
export const UI_ISOLATION_RUN_ENV = "OC_FLEET_UI_ISOLATION_RUN"

/**
 * Owned port over the kernel's virtualization report. Production reads it
 * from the operating system; tests inject a fake so both isolated and bare
 * metal runtimes are covered deterministically.
 */
export type IsolationRuntimeProbe = {
    /** Returns a hypervisor name when the kernel reports a virtual machine, or null. */
    virtualization(): string | null
}

/** Runtime facts the verifier checks against the live channel. */
export type IsolationRuntime = {
    env: Record<string, string | undefined>
    cwd: string
    channel: IsolationChannel
    probe: IsolationRuntimeProbe
}

/**
 * The owned verifier port the launch guard depends on. It resolves to null
 * when the runtime is isolated and a short reason otherwise.
 */
export type IsolationVerifier = {
    verify(marker: IsolationMarker): Promise<string | null>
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
 * satisfy this check. Windows guests are unsupported because the runner's
 * disposable integration gate covers macOS and Linux guests only.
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
export function currentSystemVirtualization(
    platform: NodeJS.Platform = process.platform,
    readFile: (path: string) => string | undefined = readSystemFile,
    readMac: () => string | null = readMacVirtualization,
): string | null {
    return detectVirtualization(platform, readFile, readMac)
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

function isInside(child: string, parent: string): boolean {
    const nested = relative(canonicalPath(parent), canonicalPath(child))
    return nested === "" || (!nested.startsWith(`..${sep}`) && nested !== ".." && !isAbsolute(nested))
}

/**
 * Builds the verifier at a composition root. Every marker requires the kernel
 * virtualization signal, a root-owned live channel, and a matching nonce, run,
 * and repository. `ci` additionally requires the provider facts of a
 * disposable GitHub-hosted runner.
 */
export function createRuntimeIsolationVerifier(runtime: IsolationRuntime): IsolationVerifier {
    return {
        async verify(marker) {
            const { env, cwd, probe, channel } = runtime
            const virtualization = probe.virtualization()
            if (!virtualization) {
                return "the operating system does not report a virtualized kernel; a self-issued isolation marker is not proof"
            }
            const channelPath = env[UI_ISOLATION_CHANNEL_ENV]
            if (!channelPath) return `runtime isolation channel is missing (${UI_ISOLATION_CHANNEL_ENV})`
            if (!isAbsolute(channelPath)) return "runtime isolation channel path is not absolute"
            const nonce = randomBytes(16).toString("hex")
            const attestation = await channel.attest(channelPath, nonce)
            if (attestation === undefined) return "the runner-owned isolation channel did not attest this run"
            if (attestation.nonce !== nonce) return "the isolation channel answered a different challenge"
            const run = env[UI_ISOLATION_RUN_ENV]
            if (!run) return `runtime isolation channel has no expected run (${UI_ISOLATION_RUN_ENV})`
            if (attestation.run !== run) return "the isolation channel names a different run"
            if (typeof attestation.repo !== "string" || !isAbsolute(attestation.repo)) {
                return "the isolation channel does not name an absolute repository"
            }
            if (!isInside(cwd, attestation.repo))
                return "the test process is not running inside the attested repository"
            if (marker === "ci") {
                if (env.CI !== "true" || env.GITHUB_ACTIONS !== "true" || env.RUNNER_ENVIRONMENT !== "github-hosted") {
                    return "the runtime is not a GitHub-hosted disposable runner"
                }
                if (env.GITHUB_RUN_ID !== run) return "the isolation channel does not match the GitHub run id"
                if (!env.GITHUB_WORKSPACE || canonicalPath(env.GITHUB_WORKSPACE) !== canonicalPath(attestation.repo)) {
                    return "the isolation channel does not match GITHUB_WORKSPACE"
                }
            }
            return null
        },
    }
}
