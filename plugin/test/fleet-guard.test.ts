import assert from "node:assert/strict"
import test from "node:test"
import { assertFleetToolAllowed, invokesOpencode, MANUAL_SESSION_BAN } from "../src/fleet-guard.ts"

const fleetAgents = ["fleet", "fleet-loop", "fleet-worker"]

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
