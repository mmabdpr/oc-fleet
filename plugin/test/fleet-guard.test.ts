import assert from "node:assert/strict"
import test from "node:test"
import {
    assertFleetToolAllowed,
    FLEET_RESUME_BAN,
    invokesOpencode,
    isFleetAgent,
    MANUAL_SESSION_BAN,
    RAW_SUBAGENT_BAN,
} from "../src/fleet-guard.ts"

const fleetAgents = ["fleet", "fleet-loop", "fleet-worker"]

function assertBlocked(agent: string, tool: string, input: unknown): void {
    assert.throws(
        () => assertFleetToolAllowed({ agent, tool, input }),
        (error: unknown) => error instanceof Error && error.message === MANUAL_SESSION_BAN,
    )
}

test("blocks direct, absolute-path, and wrapped opencode commands for Fleet agents", () => {
    const commands = [
        "opencode run --model x",
        "/opt/homebrew/bin/opencode run",
        "env FOO=1 /usr/local/bin/opencode serve",
        "bash -lc 'echo start; opencode run'",
        'sh -c "opencode run"',
        "npx -y opencode run",
        "npm exec -- opencode run",
        "sudo -u builder opencode run",
        "FOO=bar opencode run",
        "$(opencode run)",
    ]
    for (const agent of fleetAgents) {
        for (const command of commands) {
            assert.throws(
                () => assertFleetToolAllowed({ agent, tool: "bash", input: { command } }),
                (error: unknown) => error instanceof Error && error.message === MANUAL_SESSION_BAN,
                `${agent} should be blocked: ${command}`,
            )
            assert.equal(invokesOpencode(command), true, command)
        }
    }
})

test("allows non-opencode commands, other tools, and non-Fleet agents", () => {
    assert.equal(invokesOpencode("echo opencode is a word"), false)
    assert.equal(invokesOpencode("grep -R opencode ."), false)
    assert.equal(invokesOpencode("git commit -m 'fix opencode docs'"), false)
    assert.doesNotThrow(() =>
        assertFleetToolAllowed({
            agent: "fleet-worker",
            tool: "read",
            input: { command: "opencode run" },
        }),
    )
    assert.doesNotThrow(() =>
        assertFleetToolAllowed({
            agent: "build",
            tool: "bash",
            input: { command: "opencode run" },
        }),
    )
})

test("handles Windows and quoted executable paths", () => {
    assert.equal(invokesOpencode('"C:\\Program Files\\OpenCode\\opencode.exe" run'), true)
    assert.equal(invokesOpencode("cmd /c opencode run"), true)
    assert.equal(invokesOpencode('pwsh -Command "opencode run"'), true)
})

test("resolves wrappers, package runners, and shell command flags", () => {
    const blocked = [
        "opencode",
        "eval opencode run",
        "xargs opencode run",
        "timeout 10 opencode run",
        "sudo -E opencode run",
        "sudo FOO=1 opencode run",
        "nohup nice -n 10 opencode run",
        "pnpm exec opencode run",
        "bun x opencode run",
        "yarn dlx opencode run",
        "sh -c opencode",
        "bash -x -c opencode",
        "zsh -lc opencode",
        "fish -c opencode",
        "pwsh -NoProfile -Command opencode",
        "powershell /c opencode",
        "C:\\tools\\opencode.CMD run",
        "&opencode run",
        "echo `opencode run`",
        "echo $(opencode run)",
    ]
    for (const command of blocked) {
        assert.equal(invokesOpencode(command), true, command)
    }
})

test("allows commands that only mention opencode or have nothing to run", () => {
    const allowed = [
        "",
        "FOO=1",
        "npx -y",
        "bash script.sh",
        "bash -c",
        "echo C:\\Users\\me",
        "echo 'a\\b'",
        "echo a\\ b",
        "echo $()",
        "echo ``",
        "grep -R opencode .",
    ]
    for (const command of allowed) {
        assert.equal(invokesOpencode(command), false, command)
    }
})

test("guards against runaway recursion depth", () => {
    assert.equal(invokesOpencode("opencode run", 6), false)
    assert.equal(invokesOpencode("opencode run", 5), true)
})

test("task child roles are outside the Fleet hook and rely on host permissions", () => {
    // Arrange
    const childRoles = ["fleet-reviewer", "fleet-verifier", "fleet-architect", "fleet-scout"]

    // Act
    const covered = childRoles.map((role) => isFleetAgent(role))

    // Assert
    assert.deepEqual(covered, [false, false, false, false])
})

test("agent identity ignores case, whitespace, and path prefixes", () => {
    assert.equal(isFleetAgent("fleet"), true)
    assert.equal(isFleetAgent(" Fleet-Worker "), true)
    assert.equal(isFleetAgent("agents/fleet-loop"), true)
    assert.equal(isFleetAgent("C:\\agents\\fleet"), true)
    assert.equal(isFleetAgent("fleet-other"), false)
    assert.equal(isFleetAgent(""), false)
})

test("rejects opencode from string, array, and args tool inputs", () => {
    assertBlocked("fleet", "BASH", "opencode run")
    assertBlocked("fleet", "shell", { command: ["opencode", "run"] })
    assertBlocked("fleet", "run", { args: ["opencode", "run"] })
    assertBlocked("fleet", "cmd", { command: "   ", cmd: "opencode run" })
    assertBlocked("fleet", "exec", { command: [1, 2], args: ["opencode", "run"] })
})

test("allows tool calls without a resolvable command", () => {
    for (const input of [{}, 42, null, true, { command: "   " }, { args: [1, 2] }, { command: [1, 2] }]) {
        assert.doesNotThrow(() => assertFleetToolAllowed({ agent: "fleet", tool: "bash", input }))
    }
    assert.doesNotThrow(() => assertFleetToolAllowed({ agent: "fleet", tool: "read", input: { args: ["opencode"] } }))
    assert.doesNotThrow(() => assertFleetToolAllowed({ agent: "build", tool: "bash", input: ["opencode"] }))
})

// Test kind: state-based unit. Raw subagent dispatch for task-bound roles and raw
// resumes are denied for Fleet callers; only taskless scouts stay allowed. Each
// case is one Act.
function thrownBy(action: () => void): unknown {
    try {
        action()
        return undefined
    } catch (error) {
        return error
    }
}

const DENIED_DISPATCHES: readonly Record<string, unknown>[] = [
    { agent: "fleet-worker" },
    { agent: "worker" },
    { agent: "fleet-reviewer" },
    { role: "reviewer" },
    { subagent_type: "fleet-verifier" },
    { agent: "fleet-architect" },
    { agent: "fleet-scout", task: "T-1" },
    { agent: "fleet-scout", task_id: "T-2" },
    { agent: "fleet-scout", prompt: "Investigate task T-123 and report" },
]

for (const caller of ["fleet", "fleet-loop", "fleet-worker"]) {
    for (const input of DENIED_DISPATCHES) {
        test(`denies ${caller} the raw subagent ${JSON.stringify(input)}`, () => {
            // Arrange
            const call = { agent: caller, tool: "subagent", input }

            // Act
            const error = thrownBy(() => assertFleetToolAllowed(call))

            // Assert
            assert.ok(error instanceof Error)
            assert.equal(error.message, RAW_SUBAGENT_BAN)
        })
    }
}

const DENIED_RESUMES: readonly Record<string, unknown>[] = [
    { agent: "fleet", resume: "ses_existing" },
    { agent: "fleet-loop", sessionID: "ses_existing" },
    { agent: "fleet-worker", resume: true },
    { agent: "fleet-reviewer", session_id: "ses_existing" },
    { agent: "fleet-scout", resume: true },
    { resume: "ses_existing" },
    { sessionID: "ses_existing", prompt: "continue" },
    { agent: "  ", session: "ses_existing" },
]

for (const input of DENIED_RESUMES) {
    test(`denies the raw resume ${JSON.stringify(input)}`, () => {
        // Arrange
        const call = { agent: "fleet", tool: "subagent", input }

        // Act
        const error = thrownBy(() => assertFleetToolAllowed(call))

        // Assert
        assert.ok(error instanceof Error)
        assert.equal(error.message, FLEET_RESUME_BAN)
    })
}

const ALLOWED_CALLS: ReadonlyArray<readonly [string, string, unknown]> = [
    ["fleet", "subagent", { agent: "fleet-scout", prompt: "Survey the repository layout" }],
    ["fleet-loop", "subagent", { agent: "fleet-scout", description: "read docs" }],
    ["build", "subagent", { agent: "fleet-worker", prompt: "T-1" }],
    ["build", "subagent", { resume: "ses_existing" }],
    ["fleet", "read", { agent: "fleet-worker", prompt: "T-1" }],
    ["fleet", "subagent", { agent: "general", resume: true }],
    ["fleet", "subagent", undefined],
    ["fleet", "subagent", null],
    ["fleet", "subagent", "text"],
    ["fleet", "subagent", 42],
    ["fleet", "subagent", []],
    ["fleet", "subagent", {}],
    ["fleet", "subagent", { prompt: "hello" }],
    ["fleet", "subagent", { agent: "   " }],
]

for (const [caller, tool, input] of ALLOWED_CALLS) {
    test(`allows ${caller} the ${tool} call ${JSON.stringify(input) ?? "without input"}`, () => {
        // Arrange
        const call = { agent: caller, tool, input }

        // Act
        const error = thrownBy(() => assertFleetToolAllowed(call))

        // Assert
        assert.equal(error, undefined)
    })
}
