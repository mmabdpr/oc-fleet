/**
 * Owned port and production adapter for the runner-owned isolation channel.
 *
 * The disposable VM runner starts a small attestation agent as root inside the
 * guest. The agent listens on a Unix socket in a root-owned directory, answers
 * a fresh nonce from the test process, and names the run and the guest
 * repository. The test process runs as a non-root user, so it cannot create or
 * replace that socket; a caller-written environment variable, marker file, or
 * proof file never satisfies the handshake on its own.
 *
 * The socket check and the probe are separate functions so the guard policy can
 * be unit tested without a real root daemon and the probe adapter can be
 * exercised against a real Unix socket.
 */

import { spawnSync } from "node:child_process"
import { accessSync, constants, lstatSync } from "node:fs"
import { dirname, resolve } from "node:path"
import { fileURLToPath } from "node:url"

/** Parsed answer from the runner-owned isolation channel. */
export type ChannelAttestation = {
    run?: unknown
    repo?: unknown
    nonce?: unknown
}

/** The owned verifier port for a live runner-owned channel. */
export type IsolationChannel = {
    /** Ask the channel to attest ``nonce`` for this run, or return undefined. */
    attest(path: string, nonce: string): Promise<ChannelAttestation | undefined>
}

/** Operating-system facts the channel check needs, injectable for tests. */
export type ChannelFacts = {
    lstat(path: string): { isSocket(): boolean; uid: number }
    currentUid(): number | undefined
    canWrite(path: string): boolean
}

/**
 * Resolves the committed probe program for the runtime that imported this
 * module. Node test runs and the VM guest expose a file module URL; the JSX
 * test environment imports through a non-file URL, so the repository-relative
 * fallback keeps the same path available there.
 */
export function probeProgramPath(moduleUrl: string, cwd: string): string {
    if (moduleUrl.startsWith("file:")) {
        return fileURLToPath(new URL("./isolation-probe.ts", moduleUrl))
    }
    return resolve(cwd, "test", "e2e", "harness", "isolation-probe.ts")
}

const probeProgram = probeProgramPath(import.meta.url, process.cwd())

export const systemChannelFacts: ChannelFacts = {
    lstat: (path) => lstatSync(path),
    currentUid: () => process.getuid?.(),
    canWrite: (path) => {
        try {
            accessSync(path, constants.W_OK)
            return true
        } catch {
            return false
        }
    },
}

/**
 * Returns null only when the socket is a live runner-owned channel endpoint:
 * a Unix socket owned by root, in a directory the test user cannot write, and
 * not inspected from a root test process (which could replace it itself).
 */
export function channelSocketProblem(path: string, facts: ChannelFacts = systemChannelFacts): string | null {
    let info: { isSocket(): boolean; uid: number }
    try {
        info = facts.lstat(path)
    } catch {
        return "the isolation channel socket is missing"
    }
    if (!info.isSocket()) return "the isolation channel path is not a Unix socket"
    if (info.uid !== 0) return "the isolation channel socket is not owned by root"
    const uid = facts.currentUid()
    if (uid === undefined) return "the current user cannot be determined"
    if (uid === 0) return "the test process runs as root"
    if (facts.canWrite(dirname(path))) return "the isolation channel directory is writable by the test user"
    return null
}

/** Injectable process launcher used to run the probe without a shell. */
export type SpawnProbe = (program: string, argv: string[]) => { status: number | null; stdout?: string | null }

/**
 * Runs the probe program and returns its raw standard output, or undefined when
 * the probe could not start or exited unsuccessfully. The probe is a small
 * committed program so its handshake behavior is covered by its own tests.
 */
export function spawnChannelProbe(
    path: string,
    nonce: string,
    spawn: SpawnProbe = (program, argv) => spawnSync(program, argv, { encoding: "utf8", timeout: 5000 }),
): string | undefined {
    let result: { status: number | null; stdout?: string | null }
    try {
        result = spawn(process.execPath, ["--experimental-strip-types", probeProgram, path, nonce])
    } catch {
        return undefined
    }
    if (result.status !== 0 || typeof result.stdout !== "string") return undefined
    return result.stdout
}

/** Parses the channel response, requiring a JSON object. */
export function parseChannelAttestation(text: string | undefined): ChannelAttestation | undefined {
    if (text === undefined) return undefined
    let parsed: unknown
    try {
        parsed = JSON.parse(text)
    } catch {
        return undefined
    }
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) return undefined
    return parsed
}

/**
 * Composes the channel adapter from the two owned operations. The composition
 * root uses the production defaults; tests inject a socket policy and probe so
 * both the refusal and the accepted handshake are covered deterministically.
 */
export function createUnixIsolationChannel(
    problem: (path: string) => string | null = channelSocketProblem,
    probe: (path: string, nonce: string) => string | undefined = spawnChannelProbe,
): IsolationChannel {
    return {
        async attest(path, nonce) {
            if (problem(path) !== null) return undefined
            return parseChannelAttestation(probe(path, nonce))
        },
    }
}

/** Production channel adapter: socket ownership check followed by a live probe. */
export const unixIsolationChannel: IsolationChannel = createUnixIsolationChannel()
