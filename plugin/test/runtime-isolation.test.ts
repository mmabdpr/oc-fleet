import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"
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
    type ProcessCommand,
    type ProcessRunner,
} from "./e2e/harness/runtime-isolation.ts"

// Boundary kinds (R-0001): state-based unit tests cover the verifier and
// platform probes with injected facts; collaboration tests record the channel
// and process-runner calls made by the verifier and default sysctl query; real
// symlink, file, and generated-process cases are true external-boundary
// integration tests. The live channel adapter also has a boundary test in
// isolation-channel.test.ts.

const VM_REPO = "/tmp/oc-fleet-ui/run-1/repo"
const VM_CHANNEL = "/var/run/oc-fleet-ui-isolation/attest.sock"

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

function appleDmi(): IsolationRuntimeProbe {
    return { virtualization: () => "dmi:apple virtualization" }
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

function markdownSection(text: string, heading: string): string {
    const start = text.indexOf(`${heading}\n`)
    if (start === -1) throw new Error(`markdown section not found: ${heading}`)
    const rest = text.slice(start + heading.length)
    const next = rest.search(/\n## /)
    return next === -1 ? rest : rest.slice(0, next)
}

function normalizedMarkdown(text: string): string {
    return text.replaceAll("`", "").replace(/\s+/g, " ").toLowerCase()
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
        name: "an Apple Virtualization DMI probe with a channel that does not answer",
        marker: "vm",
        env: vmScenario(),
        cwd: `${VM_REPO}/plugin`,
        channel: silentChannel(),
        expected: /did not attest this run/,
        probe: appleDmi(),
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

test("readMacVirtualization queries the fixed system sysctl executable by default", () => {
    // Arrange
    const commands: ProcessCommand[] = []
    const run: ProcessRunner = (command) => {
        commands.push(command)
        return "0\n"
    }

    // Act
    const result = readMacVirtualization(undefined, run)

    // Assert
    assert.equal(result, null)
    assert.deepEqual(commands, [{ executable: "/usr/sbin/sysctl", args: ["-n", "kern.hv_vmm_present"] }])
})

test(
    "readMacVirtualization reports a virtualized kernel from a non-executable sysctl fixture",
    { skip: process.platform === "win32" },
    () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-sysctl-"))
        const script = join(directory, "sysctl")
        writeFileSync(script, "printf '1\\n'\n", "utf8")
        const command: ProcessCommand = { executable: "/bin/sh", args: [script] }

        try {
            // Act
            const result = readMacVirtualization(command)

            // Assert
            assert.equal(result, "hypervisor")
        } finally {
            rmSync(directory, { recursive: true, force: true })
        }
    },
)

test(
    "readMacVirtualization reports bare metal from a non-executable sysctl fixture",
    { skip: process.platform === "win32" },
    () => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-sysctl-"))
        const script = join(directory, "sysctl")
        writeFileSync(script, "printf '0\\n'\n", "utf8")
        const command: ProcessCommand = { executable: "/bin/sh", args: [script] }

        try {
            // Act
            const result = readMacVirtualization(command)

            // Assert
            assert.equal(result, null)
        } finally {
            rmSync(directory, { recursive: true, force: true })
        }
    },
)

test("readMacVirtualization reports no signal when sysctl cannot run", () => {
    // Arrange
    const command: ProcessCommand = { executable: "/nonexistent/oc-fleet-sysctl", args: ["-n", "kern.hv_vmm_present"] }

    // Act
    const result = readMacVirtualization(command)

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
        "/sys/class/dmi/id/product_name": "QEMU Standard PC\n",
    }

    // Act
    const result = detectVirtualization(
        "linux",
        (path) => facts[path],
        () => null,
    )

    // Assert
    assert.equal(result, "dmi:qemu")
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

// Vendor-list parity contract with the VM runner guard: GuestGuardTests
// exercises GuestGuard.Verify through the same DMI-only vendor fixtures and
// physical/non-virtual fixtures below. Each fixture supplies only a product
// name and a CPU line without the hypervisor flag, so acceptance depends on
// the shared vendor phrase list. Both guards are exercised through their public
// verification paths rather than private source declarations, so
// behavior-preserving refactors stay green and dropping any supported vendor
// phrase fails these behavior checks.
const sharedDmiVirtualizationCases: readonly { product: string; detected: string | null }[] = [
    { product: "QEMU Standard PC", detected: "dmi:qemu" },
    { product: "VMware Virtual Platform", detected: "dmi:vmware" },
    { product: "VirtualBox", detected: "dmi:virtualbox" },
    { product: "KVM", detected: "dmi:kvm" },
    { product: "Google Compute Engine", detected: "dmi:google compute" },
    { product: "Apple Virtualization Generic Platform", detected: "dmi:apple virtualization" },
    { product: "Virtual Machine", detected: "dmi:virtual machine" },
    { product: "MacBookPro16,1", detected: null },
    { product: "Mac14,2", detected: null },
    { product: "Apple Inc.", detected: null },
    { product: "ThinkPad", detected: null },
]

for (const { product, detected } of sharedDmiVirtualizationCases) {
    test(`detectVirtualization matches the VM runner guard DMI case for ${product}`, () => {
        // Arrange
        const facts: Record<string, string> = {
            "/sys/class/dmi/id/product_name": `${product}\n`,
            "/proc/cpuinfo": "flags : none\n",
        }

        // Act
        const result = detectVirtualization(
            "linux",
            (path) => facts[path],
            () => null,
        )

        // Assert
        assert.equal(result, detected)
    })
}

for (const { product, detected } of sharedDmiVirtualizationCases) {
    test(`the verifier matches the VM runner guard DMI case for ${product} through the production probe`, async () => {
        // Arrange
        const facts: Record<string, string> = {
            "/sys/class/dmi/id/product_name": `${product}\n`,
            "/proc/cpuinfo": "flags : none\n",
        }
        const verifier = createRuntimeIsolationVerifier({
            env: vmScenario(),
            cwd: `${VM_REPO}/plugin`,
            channel: echoChannel(),
            probe: {
                virtualization: () =>
                    currentSystemVirtualization(
                        "linux",
                        (path) => facts[path],
                        () => null,
                    ),
            },
        })

        // Act
        const reason = await verifier.verify("vm")

        // Assert
        if (detected === null) {
            assert.match(reason ?? "", /does not report a virtualized kernel/)
        } else {
            assert.equal(reason, null)
        }
    })
}

test("the VM runner isolation guard section documents the shared Apple Virtualization DMI phrase", () => {
    // Arrange
    const guide = readFileSync(fileURLToPath(new URL("../../docs/testing-vm-runner.md", import.meta.url)), "utf8")
    const section = markdownSection(guide, "## Isolation guard")
    const acceptance =
        "both the c# runner and typescript harness guards recognize apple virtualization generic platform via the apple virtualization dmi phrase. this dmi value has not been verified in a live linux guest."

    // Act
    const normalized = normalizedMarkdown(section)

    // Assert
    assert.ok(
        normalized.includes(acceptance),
        "the shared isolation section must describe both guards and the unverified DMI value",
    )
    assert.ok(!normalized.includes("does not accept this dmi value"))
})

test("the installed-panel suite guide describes the C# isolation guard and its alternate Linux signals", () => {
    // Arrange
    const guide = readFileSync(fileURLToPath(new URL("../../docs/testing-vm-runner.md", import.meta.url)), "utf8")
    const section = markdownSection(guide, "## Installed-panel suite")
    const acceptance =
        "the installed-panel suite uses the c# runner isolation guard. on linux, a matching dmi vendor phrase, a supported hypervisor file, or a hypervisor cpu flag can satisfy the kernel-signal check. run attestation is still required."

    // Act
    const normalized = normalizedMarkdown(section)

    // Assert
    assert.ok(
        normalized.includes(acceptance),
        "the installed-panel suite section must describe only the C# guard and the alternate Linux signals",
    )
    assert.ok(
        section.includes("(#isolation-guard)"),
        "the installed-panel suite section must link to the shared isolation guard section",
    )
    assert.ok(
        !normalized.includes("typescript"),
        "the installed-panel suite section must not require the TypeScript guard",
    )
    assert.ok(
        !normalized.includes("both isolation guards"),
        "the installed-panel suite section must not require both isolation guards",
    )
    assert.ok(!normalized.includes("dmi match"), "the installed-panel suite section must not require a DMI match")
})

test("the TUI testing guide links to the shared isolation guard instead of duplicating the DMI comparison", () => {
    // Arrange
    const guide = readFileSync(fileURLToPath(new URL("../../docs/testing-tui-harness.md", import.meta.url)), "utf8")

    // Act
    const normalized = normalizedMarkdown(guide)

    // Assert
    assert.ok(
        guide.includes("(testing-vm-runner.md#isolation-guard)"),
        "the TUI guide must link to the shared isolation guard section",
    )
    assert.ok(!normalized.includes("both the c# runner"), "the TUI guide must not duplicate the two-guard comparison")
    assert.ok(
        !normalized.includes("apple virtualization"),
        "the TUI guide must not duplicate the Apple Virtualization DMI details",
    )
})

test("the VM runner guide requires channel attestation even when a supported virtualization signal is present", () => {
    // Arrange
    const guide = readFileSync(fileURLToPath(new URL("../../docs/testing-vm-runner.md", import.meta.url)), "utf8")

    // Act
    const collapsed = guide.replaceAll("`", "").replace(/\s+/g, " ").toLowerCase()

    // Assert
    assert.ok(!collapsed.includes("either guard refuses only when"))
    assert.ok(collapsed.includes("the kernel-signal check fails when none of the supported signals is present"))
    assert.ok(collapsed.includes("the root-owned channel and nonce attestation below are still required"))
    assert.ok(collapsed.includes("a recognized dmi value alone does not authorize a run"))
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
