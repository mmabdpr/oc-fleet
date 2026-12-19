import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { type IsolationChannel } from "./e2e/harness/isolation-channel.ts"
import {
    canonicalPath,
    createRuntimeIsolationVerifier,
    currentSystemVirtualization,
    detectVirtualization,
    readMacVirtualization,
    readSystemFile,
    UI_ISOLATION_CHANNEL_ENV,
    UI_ISOLATION_RUN_ENV,
    type IsolationMarker,
    type IsolationRuntimeProbe,
} from "./e2e/harness/runtime-isolation.ts"

// Boundary kinds (R-0003): state-based unit tests for the owned verifier and
// the production kernel-fact adapters, which are narrow filesystem and process
// ports. The live channel adapter has its own true external-boundary test in
// isolation-channel.test.ts.

const VM_REPO = "/tmp/oc-fleet-ui/run-1/repo"
const VM_CHANNEL = "/var/run/oc-fleet-ui-isolation/attest.sock"
const CI_REPO = "/home/runner/work/oc-fleet/oc-fleet"

function echoChannel(
    overrides: { run?: unknown; repo?: unknown; nonce?: unknown } = {},
    repo: string = VM_REPO,
): IsolationChannel {
    return {
        async attest(_path, nonce) {
            return { run: "run-1", repo, nonce, ...overrides }
        },
    }
}

function silentChannel(): IsolationChannel {
    return {
        async attest() {
            return undefined
        },
    }
}

function virtualized(): IsolationRuntimeProbe {
    return { virtualization: () => "hypervisor" }
}

function bareMetal(): IsolationRuntimeProbe {
    return { virtualization: () => null }
}

function vmScenario(overrides: Record<string, string | undefined> = {}): Record<string, string | undefined> {
    return {
        [UI_ISOLATION_CHANNEL_ENV]: VM_CHANNEL,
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
        [UI_ISOLATION_CHANNEL_ENV]: VM_CHANNEL,
        [UI_ISOLATION_RUN_ENV]: "run-1",
        ...overrides,
    }
}

type RefusalScenario = {
    name: string
    marker: IsolationMarker
    env: Record<string, string | undefined>
    cwd: string
    channel: IsolationChannel
    expected: RegExp
    probe?: IsolationRuntimeProbe
}

const refusalScenarios: RefusalScenario[] = [
    {
        name: "a self-issued marker and channel answer on a bare-metal host",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel(),
        expected: /does not report a virtualized kernel/,
        probe: bareMetal(),
    },
    {
        name: "a virtualized workstation with a self-issued marker and proof file",
        marker: "vm",
        env: { OC_FLEET_UI_ISOLATION_PROOF: "/home/developer/run-1/proof.json", [UI_ISOLATION_RUN_ENV]: "run-1" },
        cwd: "/home/developer/repo/plugin",
        channel: echoChannel({ repo: "/home/developer/repo" }),
        expected: /runtime isolation channel is missing/,
    },
    {
        name: "a missing channel path",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_CHANNEL_ENV]: undefined }),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel(),
        expected: /runtime isolation channel is missing/,
    },
    {
        name: "a relative channel path",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_CHANNEL_ENV]: "attest.sock" }),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel(),
        expected: /not absolute/,
    },
    {
        name: "a channel that does not answer",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: silentChannel(),
        expected: /did not attest this run/,
    },
    {
        name: "a channel that answers a different challenge",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel({ nonce: "forged" }),
        expected: /different challenge/,
    },
    {
        name: "a missing expected run id",
        marker: "vm",
        env: vmScenario({ [UI_ISOLATION_RUN_ENV]: undefined }),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel(),
        expected: /no expected run/,
    },
    {
        name: "a channel bound to a different run",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel({ run: "run-2" }),
        expected: /different run/,
    },
    {
        name: "a channel with no repository",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel({ repo: undefined }),
        expected: /absolute repository/,
    },
    {
        name: "a channel with a relative repository",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: echoChannel({ repo: "repo" }),
        expected: /absolute repository/,
    },
    {
        name: "a working directory outside the attested repository",
        marker: "vm",
        env: vmScenario(),
        cwd: "/somewhere/else",
        channel: echoChannel(),
        expected: /not running inside the attested repository/,
    },
    {
        name: "a CI marker outside GitHub Actions",
        marker: "ci",
        env: ciScenario({ GITHUB_ACTIONS: undefined }),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        expected: /not a GitHub-hosted disposable runner/,
    },
    {
        name: "a CI marker on a self-hosted runner",
        marker: "ci",
        env: ciScenario({ RUNNER_ENVIRONMENT: "self-hosted" }),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        expected: /not a GitHub-hosted disposable runner/,
    },
    {
        name: "a CI channel for a different run id",
        marker: "ci",
        env: ciScenario({ GITHUB_RUN_ID: "run-2" }),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        expected: /does not match the GitHub run id/,
    },
    {
        name: "a CI channel without a workspace",
        marker: "ci",
        env: ciScenario({ GITHUB_WORKSPACE: undefined }),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        expected: /does not match GITHUB_WORKSPACE/,
    },
    {
        name: "a CI channel for a different workspace",
        marker: "ci",
        env: ciScenario({ GITHUB_WORKSPACE: "/home/runner/work/other/other" }),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        expected: /does not match GITHUB_WORKSPACE/,
    },
]

for (const scenario of refusalScenarios) {
    test(`the verifier refuses ${scenario.name}`, async () => {
        // Arrange
        const verifier = createRuntimeIsolationVerifier({
            env: scenario.env,
            cwd: scenario.cwd,
            channel: scenario.channel,
            probe: scenario.probe ?? virtualized(),
        })

        // Act
        const reason = await verifier.verify(scenario.marker)

        // Assert
        assert.match(reason ?? "", scenario.expected)
    })
}

test("the verifier accepts a live attested VM run and sends an absolute channel path and fresh nonce", async () => {
    // Arrange
    const observed: { path?: string; nonce?: string } = {}
    const channel: IsolationChannel = {
        async attest(path, nonce) {
            observed.path = path
            observed.nonce = nonce
            return { run: "run-1", repo: VM_REPO, nonce }
        },
    }
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel,
        probe: virtualized(),
    })

    // Act
    const reason = await verifier.verify("vm")

    // Assert
    assert.equal(reason, null)
    assert.equal(observed.path, VM_CHANNEL)
    assert.match(observed.nonce ?? "", /^[0-9a-f]{32}$/)
})

test("the verifier accepts the attested repository root itself", async () => {
    // Arrange
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: VM_REPO,
        channel: echoChannel(),
        probe: virtualized(),
    })

    // Act
    const reason = await verifier.verify("vm")

    // Assert
    assert.equal(reason, null)
})

test("the verifier accepts an attested GitHub-hosted CI run", async () => {
    // Arrange
    const verifier = createRuntimeIsolationVerifier({
        env: ciScenario(),
        cwd: `${CI_REPO}/plugin`,
        channel: echoChannel({}, CI_REPO),
        probe: virtualized(),
    })

    // Act
    const reason = await verifier.verify("ci")

    // Assert
    assert.equal(reason, null)
})

test("the verifier accepts a working directory under a symlinked repository ancestor", async () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-alias-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(join(real, "repo", "plugin"), { recursive: true })
    symlinkSync(real, link)
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: join(link, "repo", "plugin"),
        channel: echoChannel({ repo: join(real, "repo") }),
        probe: virtualized(),
    })

    try {
        // Act
        const reason = await verifier.verify("vm")

        // Assert
        assert.equal(reason, null)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the verifier accepts an attested repository reached through a symlinked ancestry", async () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-alias-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(join(real, "repo", "plugin"), { recursive: true })
    symlinkSync(real, link)
    const verifier = createRuntimeIsolationVerifier({
        env: vmScenario(),
        cwd: join(real, "repo", "plugin"),
        channel: echoChannel({ repo: join(link, "repo") }),
        probe: virtualized(),
    })

    try {
        // Act
        const reason = await verifier.verify("vm")

        // Assert
        assert.equal(reason, null)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("canonicalPath resolves an existing symlink", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-canonical-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(real)
    symlinkSync(real, link)

    try {
        // Act
        const resolved = canonicalPath(link)

        // Assert
        assert.equal(resolved, canonicalPath(real))
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("canonicalPath keeps a missing path anchored to its existing ancestor", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-canonical-"))
    const real = join(directory, "real")
    const link = join(directory, "alias")
    mkdirSync(real)
    symlinkSync(real, link)

    try {
        // Act
        const resolved = canonicalPath(join(link, "missing"))

        // Assert
        assert.equal(resolved, join(canonicalPath(real), "missing"))
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readSystemFile returns file text", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-system-file-"))
    const path = join(directory, "fact.txt")
    writeFileSync(path, "fact", "utf8")

    try {
        // Act
        const text = readSystemFile(path)

        // Assert
        assert.equal(text, "fact")
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("readSystemFile treats a missing file as absent", () => {
    // Arrange
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-system-file-"))

    try {
        // Act
        const text = readSystemFile(join(directory, "missing.txt"))

        // Assert
        assert.equal(text, undefined)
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

test("the production virtualization probe reports the macOS kernel signal", () => {
    // Act
    const result = currentSystemVirtualization(
        "darwin",
        () => undefined,
        () => "hypervisor",
    )

    // Assert
    assert.equal(result, "hypervisor")
})

test("the production virtualization probe reports bare metal without a kernel signal", () => {
    // Act
    const result = currentSystemVirtualization(
        "linux",
        () => undefined,
        () => null,
    )

    // Assert
    assert.equal(result, null)
})
