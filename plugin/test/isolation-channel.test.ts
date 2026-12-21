import assert from "node:assert/strict"
import { spawn } from "node:child_process"
import { createServer as createNetServer } from "node:net"
import { mkdtempSync, readFileSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
import {
    channelSocketProblem,
    createUnixIsolationChannel,
    parseChannelAttestation,
    probeProgramPath,
    spawnChannelProbe,
    systemChannelFacts,
    unixIsolationChannel,
    type ChannelFacts,
} from "./e2e/harness/isolation-channel.ts"

// Boundary kinds (R-0003): state-based unit tests for the pure channel policy
// and the composition function, plus true external-boundary integration tests
// for the Unix-socket probe adapter at the operating-system process boundary.

function facts(overrides: Partial<ChannelFacts> = {}): ChannelFacts {
    return {
        lstat: () => ({ isSocket: () => true, uid: 0 }),
        currentUid: () => 501,
        canWrite: () => false,
        ...overrides,
    }
}

test("the channel policy rejects a missing socket", () => {
    // Arrange
    const osFacts = facts({
        lstat: () => {
            throw new Error("missing")
        },
    })

    // Act
    const problem = channelSocketProblem("/missing", osFacts)

    // Assert
    assert.match(problem ?? "", /socket is missing/)
})

test("the channel policy rejects a path that is not a socket", () => {
    // Arrange
    const osFacts = facts({ lstat: () => ({ isSocket: () => false, uid: 0 }) })

    // Act
    const problem = channelSocketProblem("/tmp/file", osFacts)

    // Assert
    assert.match(problem ?? "", /not a Unix socket/)
})

test("the channel policy rejects a socket not owned by root", () => {
    // Arrange
    const osFacts = facts({ lstat: () => ({ isSocket: () => true, uid: 501 }) })

    // Act
    const problem = channelSocketProblem("/tmp/sock", osFacts)

    // Assert
    assert.match(problem ?? "", /not owned by root/)
})

test("the channel policy rejects a runtime whose user cannot be determined", () => {
    // Arrange
    const osFacts = facts({ currentUid: () => undefined })

    // Act
    const problem = channelSocketProblem("/tmp/sock", osFacts)

    // Assert
    assert.match(problem ?? "", /current user cannot be determined/)
})

test("the channel policy rejects a test process that runs as root", () => {
    // Arrange
    const osFacts = facts({ currentUid: () => 0 })

    // Act
    const problem = channelSocketProblem("/tmp/sock", osFacts)

    // Assert
    assert.match(problem ?? "", /test process runs as root/)
})

test("the channel policy rejects a socket directory the test user can write", () => {
    // Arrange
    const osFacts = facts({ canWrite: () => true })

    // Act
    const problem = channelSocketProblem("/tmp/sock", osFacts)

    // Assert
    assert.match(problem ?? "", /writable by the test user/)
})

test("the channel policy accepts a root-owned socket in a non-writable directory", () => {
    // Arrange
    const osFacts = facts()

    // Act
    const problem = channelSocketProblem("/run/oc-fleet/attest.sock", osFacts)

    // Assert
    assert.equal(problem, null)
})

test("the channel parser rejects missing probe output", () => {
    // Act
    const attestation = parseChannelAttestation(undefined)

    // Assert
    assert.equal(attestation, undefined)
})

test("the channel parser rejects invalid JSON", () => {
    // Act
    const attestation = parseChannelAttestation("not-json")

    // Assert
    assert.equal(attestation, undefined)
})

test("the channel parser rejects a JSON array", () => {
    // Act
    const attestation = parseChannelAttestation("[]")

    // Assert
    assert.equal(attestation, undefined)
})

test("the channel parser rejects JSON null", () => {
    // Act
    const attestation = parseChannelAttestation("null")

    // Assert
    assert.equal(attestation, undefined)
})

test("the channel parser accepts a JSON object", () => {
    // Arrange
    const text = JSON.stringify({ run: "run-1", repo: "/repo", nonce: "abc" })

    // Act
    const attestation = parseChannelAttestation(text)

    // Assert
    assert.deepEqual(attestation, { run: "run-1", repo: "/repo", nonce: "abc" })
})

test("the probe path follows a file module URL", () => {
    // Act
    const path = probeProgramPath("file:///workspace/plugin/test/e2e/harness/isolation-channel.ts", "/tmp")

    // Assert
    assert.equal(path, "/workspace/plugin/test/e2e/harness/isolation-probe.ts")
})

test("the probe path falls back to the repository for a non-file module URL", () => {
    // Act
    const path = probeProgramPath("http://localhost/isolation-channel.ts", "/workspace/plugin")

    // Assert
    assert.equal(path, "/workspace/plugin/test/e2e/harness/isolation-probe.ts")
})

test("the probe launcher treats an unsuccessful probe exit as no attestation", () => {
    // Act
    const output = spawnChannelProbe("/socket", "nonce", () => ({ status: 1, stdout: "" }))

    // Assert
    assert.equal(output, undefined)
})

test("the probe launcher treats a missing standard output as no attestation", () => {
    // Act
    const output = spawnChannelProbe("/socket", "nonce", () => ({ status: 0, stdout: null }))

    // Assert
    assert.equal(output, undefined)
})

test("the probe launcher treats a spawn failure as no attestation", () => {
    // Act
    const output = spawnChannelProbe("/socket", "nonce", () => {
        throw new Error("cannot spawn")
    })

    // Assert
    assert.equal(output, undefined)
})

test("the probe launcher returns probe standard output", () => {
    // Act
    const output = spawnChannelProbe("/socket", "nonce", () => ({ status: 0, stdout: '{"run":"run-1"}' }))

    // Assert
    assert.equal(output, '{"run":"run-1"}')
})

test("the composed channel refuses when the socket policy rejects the endpoint", async () => {
    // Arrange
    let probed = false
    const channel = createUnixIsolationChannel(
        () => "not owned by root",
        () => {
            probed = true
            return "{}"
        },
    )

    // Act
    const attestation = await channel.attest("/socket", "nonce")

    // Assert
    assert.equal(attestation, undefined)
    assert.equal(probed, false)
})

test("the composed channel returns a parsed attestation for an accepted endpoint", async () => {
    // Arrange
    const channel = createUnixIsolationChannel(
        () => null,
        (_path, nonce) => JSON.stringify({ run: "run-1", repo: "/repo", nonce }),
    )

    // Act
    const attestation = await channel.attest("/socket", "nonce")

    // Assert
    assert.deepEqual(attestation, { run: "run-1", repo: "/repo", nonce: "nonce" })
})

test("the composed channel rejects unparsable probe output", async () => {
    // Arrange
    const channel = createUnixIsolationChannel(
        () => null,
        () => "not-json",
    )

    // Act
    const attestation = await channel.attest("/socket", "nonce")

    // Assert
    assert.equal(attestation, undefined)
})

test("the system channel facts report a writable directory", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-channel-facts-"))

    try {
        // Act
        const writable = systemChannelFacts.canWrite(directory)

        // Assert
        assert.equal(writable, true)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the system channel facts report a missing directory as not writable", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-channel-facts-"))

    try {
        // Act
        const writable = systemChannelFacts.canWrite(join(directory, "missing"))

        // Assert
        assert.equal(writable, false)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the system channel facts report the current process user", () => {
    // Act
    const uid = systemChannelFacts.currentUid()

    // Assert
    assert.equal(uid, process.getuid?.())
})

test("the production channel refuses a real socket owned by the test user", async () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-channel-"))
    const socketPath = join(directory, "attest.sock")
    const server = createNetServer()
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))

    try {
        // Act
        const attestation = await unixIsolationChannel.attest(socketPath, "nonce")

        // Assert
        assert.equal(attestation, undefined)
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the production channel refuses a missing socket", async () => {
    // Act
    const attestation = await unixIsolationChannel.attest("/nonexistent/attest.sock", "nonce")

    // Assert
    assert.equal(attestation, undefined)
})

test("the probe program answers a real root-style agent process", async () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-probe-"))
    const socketPath = join(directory, "attest.sock")
    const readyPath = join(directory, "ready")
    const agentProgram = fileURLToPath(new URL("./e2e/harness/isolation-agent.ts", import.meta.url))
    const agent = spawn(
        process.execPath,
        [
            "--experimental-strip-types",
            agentProgram,
            "--socket",
            socketPath,
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            readyPath,
            "--lease-seconds",
            "60",
        ],
        { stdio: "ignore" },
    )
    try {
        await new Promise<void>((resolve, reject) => {
            agent.once("error", reject)
            const timer = setInterval(() => {
                try {
                    if (readFileSync(readyPath, "utf8") === "ready\n") {
                        clearInterval(timer)
                        resolve()
                    }
                } catch {
                    // Not ready yet.
                }
            }, 20)
        })

        // Act
        const output = spawnChannelProbe(socketPath, "nonce-1")

        // Assert
        assert.deepEqual(JSON.parse(output ?? "null"), { run: "run-1", repo: "/repo", nonce: "nonce-1" })
    } finally {
        agent.kill("SIGTERM")
        rmSync(directory, { recursive: true, force: true })
    }
})
