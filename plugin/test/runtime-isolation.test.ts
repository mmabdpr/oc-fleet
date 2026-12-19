import assert from "node:assert/strict"
import { mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import {
    createRuntimeIsolationVerifier,
    readIsolationProofFile,
    UI_ISOLATION_PROOF_ENV,
    UI_ISOLATION_RUN_ENV,
    type IsolationMarker,
    type IsolationProofReader,
} from "./e2e/harness/runtime-isolation.ts"

// Boundary kinds (R-0003): state-based unit tests for the owned verifier and
// the production attestation-file adapter, which is a narrow filesystem port.

const VM_REPO = "/tmp/oc-fleet-ui/run-1/repo"
const VM_PROOF_PATH = "/tmp/oc-fleet-ui/run-1/isolation/proof.json"
const CI_REPO = "/home/runner/work/oc-fleet/oc-fleet"
const CI_TEMP = "/home/runner/work/_temp"
const CI_PROOF_PATH = `${CI_TEMP}/oc-fleet-ui-isolation/proof.json`

function reader(text: string | undefined): IsolationProofReader {
    return { read: () => text }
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
}

const refusalScenarios: RefusalScenario[] = [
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
