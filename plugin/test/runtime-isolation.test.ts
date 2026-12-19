import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import {
    canonicalPath,
    createRuntimeIsolationVerifier,
    currentSystemVirtualization,
    detectVirtualization,
    readIsolationProofFile,
    readMacVirtualization,
    readSystemFile,
    UI_ISOLATION_PROOF_ENV,
    UI_ISOLATION_RUN_ENV,
    type IsolationMarker,
    type IsolationProofReader,
    type IsolationRuntimeProbe,
} from "./e2e/harness/runtime-isolation.ts"

// Boundary kinds (R-0003): state-based unit tests for the owned verifier and
// the production attestation-file and kernel-fact adapters, which are narrow
// filesystem and process ports.

const VM_REPO = "/tmp/oc-fleet-ui/run-1/repo"
const VM_PROOF_PATH = "/tmp/oc-fleet-ui/run-1/isolation/proof.json"
const CI_REPO = "/home/runner/work/oc-fleet/oc-fleet"
const CI_TEMP = "/home/runner/work/_temp"
const CI_PROOF_PATH = `${CI_TEMP}/oc-fleet-ui-isolation/proof.json`

function reader(text: string | undefined): IsolationProofReader {
    return { read: () => text }
}

function virtualized(): IsolationRuntimeProbe {
    return { virtualization: () => "hypervisor" }
}

function bareMetal(): IsolationRuntimeProbe {
    return { virtualization: () => null }
}

function proofJson(marker: IsolationMarker, run: string, repo: string): string {
    return JSON.stringify({ marker, run, repo })
}

function vmScenario(overrides: Record<string, string | undefined> = {}): Record<string, string | undefined> {
    return {
        [UI_ISOLATION_PROOF_ENV]: VM_PROOF_PATH,
        [UI_ISOLATION_RUN_ENV]: "run-1",
        ...overrides,
    }
}

function ciScenario(overrides: Record<string, string | undefined> = {}): Record<string, string | undefined> {
    return {
        CI: "true",
        GITHUB_ACTIONS: "true",
        RUNNER_ENVIRONMENT: "github-hosted",
        GITHUB_RUN_ID: "run-1",
        GITHUB_WORKSPACE: CI_REPO,
        RUNNER_TEMP: CI_TEMP,
        [UI_ISOLATION_PROOF_ENV]: CI_PROOF_PATH,
        [UI_ISOLATION_RUN_ENV]: "run-1",
        ...overrides,
    }
}

type RefusalScenario = {
    name: string
    marker: IsolationMarker
    env: Record<string, string | undefined>
    proof: string | undefined
    cwd: string
    expected: RegExp
    probe?: IsolationRuntimeProbe
}

const refusalScenarios: RefusalScenario[] = [
    {
        name: "a self-issued attestation on a bare-metal host",
        marker: "vm",
        env: vmScenario(),
        proof: proofJson("vm", "run-1", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /does not report a virtualized kernel/,
        probe: bareMetal(),
    },
    {
        name: "a missing attestation path",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_PROOF_ENV]: undefined }),
        proof: proofJson("vm", "run-1", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /proof is missing/,
    },
    {
        name: "a relative attestation path",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_PROOF_ENV]: "proof.json" }),
        proof: proofJson("vm", "run-1", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /not absolute/,
    },
    {
        name: "an unreadable attestation file",
        marker: "vm",
        env: vmScenario(),
        proof: undefined,
        cwd: `${VM_REPO}/plugin`,
        expected: /not a regular file/,
    },
    {
        name: "an attestation that is not JSON",
        marker: "vm",
        env: vmScenario(),
        proof: "not-json",
        cwd: `${VM_REPO}/plugin`,
        expected: /not valid JSON/,
    },
    {
        name: "an attestation that is not a JSON object",
        marker: "vm",
        env: vmScenario(),
        proof: "42",
        cwd: `${VM_REPO}/plugin`,
        expected: /not valid JSON/,
    },
    {
        name: "a null attestation",
        marker: "vm",
        env: vmScenario(),
        proof: "null",
        cwd: `${VM_REPO}/plugin`,
        expected: /not valid JSON/,
    },
    {
        name: "an attestation for a different marker",
        marker: "vm",
        env: vmScenario(),
        proof: proofJson("ci", "run-1", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /different marker/,
    },
    {
        name: "a missing expected run id",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_RUN_ENV]: undefined }),
        proof: proofJson("vm", "run-1", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /no expected run/,
    },
    {
        name: "an attestation for a different run",
        marker: "vm",
        env: vmScenario(),
        proof: proofJson("vm", "run-2", VM_REPO),
        cwd: `${VM_REPO}/plugin`,
        expected: /different run/,
    },
    {
        name: "an attestation without a repository",
        marker: "vm",
        env: vmScenario(),
        proof: JSON.stringify({ marker: "vm", run: "run-1" }),
        cwd: `${VM_REPO}/plugin`,
        expected: /absolute repository/,
    },
    {
        name: "an attestation with a relative repository",
        marker: "vm",
        env: vmScenario(),
        proof: proofJson("vm", "run-1", "repo"),
        cwd: `${VM_REPO}/plugin`,
        expected: /absolute repository/,
    },
    {
        name: "a working directory outside the attested repository",
        marker: "vm",
        env: vmScenario(),
        proof: proofJson("vm", "run-1", VM_REPO),
        cwd: "/somewhere/else",
        expected: /not running inside the attested repository/,
    },
    {
        name: "a CI marker outside GitHub Actions",
        marker: "ci",
        env: ciScenario({ GITHUB_ACTIONS: undefined }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /not a GitHub-hosted disposable runner/,
    },
    {
        name: "a CI marker on a self-hosted runner",
        marker: "ci",
        env: ciScenario({ RUNNER_ENVIRONMENT: "self-hosted" }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /not a GitHub-hosted disposable runner/,
    },
    {
        name: "a CI attestation for a different run id",
        marker: "ci",
        env: ciScenario({ GITHUB_RUN_ID: "run-2" }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /does not match the GitHub run id/,
    },
    {
        name: "a CI attestation without a workspace",
        marker: "ci",
        env: ciScenario({ GITHUB_WORKSPACE: undefined }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /does not match GITHUB_WORKSPACE/,
    },
    {
        name: "a CI attestation for a different workspace",
        marker: "ci",
        env: ciScenario({ GITHUB_WORKSPACE: "/home/runner/work/other/other" }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /does not match GITHUB_WORKSPACE/,
    },
    {
        name: "a CI attestation without a temp root",
        marker: "ci",
        env: ciScenario({ RUNNER_TEMP: undefined }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /not stored under RUNNER_TEMP/,
    },
    {
        name: "a CI attestation outside the temp root",
        marker: "ci",
        env: ciScenario({ [UI_ISOLATION_PROOF_ENV]: "/home/runner/work/proof.json" }),
        proof: proofJson("ci", "run-1", CI_REPO),
        cwd: `${CI_REPO}/plugin`,
        expected: /not stored under RUNNER_TEMP/,
    },
]

for (const scenario of refusalScenarios) {
    test(`the verifier refuses ${scenario.name}`, () => {
        // Arrange
        const verifier = createRuntimeIsolationVerifier({
            env: scenario.env,
            cwd: scenario.cwd,
            readProof: reader(scenario.proof),
            probe: scenario.probe ?? virtualized(),
        })

        // Act
        const reason = verifier.verify(scenario.marker)

        // Assert
        assert.match(reason ?? "", scenario.expected)
    })
}

test("the verifier accepts an attested VM run", () => {
    // Arrange
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        readProof: reader(proofJson("vm", "run-1", VM_REPO)),
        probe: virtualized(),
    })

    // Act
    const reason = verifier.verify("vm")

    // Assert
    assert.equal(reason, null)
})

test("the verifier accepts the attested repository root itself", () => {
    // Arrange
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: VM_REPO,
        readProof: reader(proofJson("vm", "run-1", VM_REPO)),
        probe: virtualized(),
    })

    // Act
    const reason = verifier.verify("vm")

    // Assert
    assert.equal(reason, null)
})

test("the verifier accepts an attested GitHub-hosted CI run", () => {
    // Arrange
    const verifier = createRuntimeIsolationVerifier({
        env: ciScenario(),
        cwd: `${CI_REPO}/plugin`,
        readProof: reader(proofJson("ci", "run-1", CI_REPO)),
        probe: virtualized(),
    })

    // Act
    const reason = verifier.verify("ci")

    // Assert
    assert.equal(reason, null)
})

test("the production reader returns a regular attestation file", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-proof-"))
    const path = join(directory, "proof.json")
    writeFileSync(path, proofJson("vm", "run-1", VM_REPO), "utf8")

    try {
        // Act
        const text = readIsolationProofFile(path)

        // Assert
        assert.equal(text, proofJson("vm", "run-1", VM_REPO))
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the production reader refuses a symlinked attestation file", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-proof-"))
    const target = join(directory, "target.json")
    const link = join(directory, "proof.json")
    writeFileSync(target, proofJson("vm", "run-1", VM_REPO), "utf8")
    symlinkSync(target, link)

    try {
        // Act
        const text = readIsolationProofFile(link)

        // Assert
        assert.equal(text, undefined)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the production reader reports a missing attestation file", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-proof-"))

    try {
        // Act
        const text = readIsolationProofFile(join(directory, "missing.json"))

        // Assert
        assert.equal(text, undefined)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the verifier accepts a working directory under a symlinked repository ancestor", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-alias-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(join(real, "repo", "plugin"), { recursive: true })
    symlinkSync(real, link)
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: join(link, "repo", "plugin"),
        readProof: reader(proofJson("vm", "run-1", join(real, "repo"))),
        probe: virtualized(),
    })

    try {
        // Act
        const reason = verifier.verify("vm")

        // Assert
        assert.equal(reason, null)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the verifier accepts an attested repository reached through a symlinked ancestry", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-alias-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(join(real, "repo", "plugin"), { recursive: true })
    symlinkSync(real, link)
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: join(real, "repo", "plugin"),
        readProof: reader(proofJson("vm", "run-1", join(link, "repo"))),
        probe: virtualized(),
    })

    try {
        // Act
        const reason = verifier.verify("vm")

        // Assert
        assert.equal(reason, null)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("canonicalPath resolves an existing symlink and keeps a missing path absolute", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-canonical-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(real)
    symlinkSync(real, link)

    try {
        // Act
        const existing = canonicalPath(link)
        const missing = canonicalPath(join(link, "missing"))

        // Assert
        assert.equal(existing, canonicalPath(real))
        assert.equal(missing, join(canonicalPath(real), "missing"))
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readSystemFile returns file text and treats a missing file as absent", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-system-file-"))
    const path = join(directory, "fact.txt")
    writeFileSync(path, "fact", "utf8")

    try {
        // Act
        const present = readSystemFile(path)
        const missing = readSystemFile(join(directory, "missing.txt"))

        // Assert
        assert.equal(present, "fact")
        assert.equal(missing, undefined)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readMacVirtualization reports a virtualized kernel from the sysctl answer", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-sysctl-"))
    const sysctl = join(directory, "sysctl")
    writeFileSync(sysctl, "#!/bin/sh\nprintf '1\\n'\n", { mode: 0o755 })

    try {
        // Act
        const result = readMacVirtualization(sysctl)

        // Assert
        assert.equal(result, "hypervisor")
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readMacVirtualization reports bare metal when the sysctl answer is zero", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-sysctl-"))
    const sysctl = join(directory, "sysctl")
    writeFileSync(sysctl, "#!/bin/sh\nprintf '0\\n'\n", { mode: 0o755 })

    try {
        // Act
        const result = readMacVirtualization(sysctl)

        // Assert
        assert.equal(result, null)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readMacVirtualization reports no signal when sysctl cannot run", () => {
    // Act
    const result = readMacVirtualization("/nonexistent/oc-fleet-sysctl")

    // Assert
    assert.equal(result, null)
})

test("detectVirtualization trusts the macOS answer on Darwin", () => {
    // Act
    const result = detectVirtualization(
        "darwin",
        () => undefined,
        () => "hypervisor",
    )

    // Assert
    assert.equal(result, "hypervisor")
})

test("detectVirtualization reports no signal on an unsupported platform", () => {
    // Act
    const result = detectVirtualization(
        "win32",
        () => "hypervisor",
        () => null,
    )

    // Assert
    assert.equal(result, null)
})

test("detectVirtualization recognizes a Linux hypervisor vendor", () => {
    // Arrange
    const facts: Record<string, string> = {
        "/sys/class/dmi/id/product_name": "Parallels Virtual Platform\n",
    }

    // Act
    const result = detectVirtualization(
        "linux",
        (path) => facts[path],
        () => null,
    )

    // Assert
    assert.equal(result, "dmi:parallels")
})

test("detectVirtualization recognizes a Linux hypervisor type", () => {
    // Arrange
    const facts: Record<string, string> = {
        "/sys/hypervisor/type": "xen\n",
    }

    // Act
    const result = detectVirtualization(
        "linux",
        (path) => facts[path],
        () => null,
    )

    // Assert
    assert.equal(result, "xen")
})

test("detectVirtualization recognizes the Linux hypervisor CPU flag", () => {
    // Arrange
    const facts: Record<string, string> = {
        "/proc/cpuinfo": "flags : fpu vme hypervisor\n",
    }

    // Act
    const result = detectVirtualization(
        "linux",
        (path) => facts[path],
        () => null,
    )

    // Assert
    assert.equal(result, "hypervisor")
})

test("detectVirtualization reports no signal for a bare-metal Linux kernel", () => {
    // Arrange
    const facts: Record<string, string> = {
        "/proc/cpuinfo": "flags : fpu vme\n",
    }

    // Act
    const result = detectVirtualization(
        "linux",
        (path) => facts[path],
        () => null,
    )

    // Assert
    assert.equal(result, null)
})

test("detectVirtualization treats missing Linux facts as bare metal", () => {
    // Act
    const result = detectVirtualization(
        "linux",
        () => undefined,
        () => null,
    )

    // Assert
    assert.equal(result, null)
})

test("the production virtualization probe reports a signal or bare metal", () => {
    // Act
    const result = currentSystemVirtualization()

    // Assert
    assert.ok(result === null || typeof result === "string")
})
