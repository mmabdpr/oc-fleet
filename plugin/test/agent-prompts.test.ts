import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { fileURLToPath } from "node:url"

// Boundary kind (R-0003): state-based unit tests over the shipped coordinator
// prompts, which are plain text assets with no collaborators.

const promptFiles = ["fleet-loop.md", "fleet.md"] as const

function readPrompt(name: string): string {
    return readFileSync(fileURLToPath(new URL(`../../agents/${name}`, import.meta.url)), "utf8")
}

function stuckWorkSection(prompt: string): string {
    const start = prompt.indexOf("### Stuck-work check")
    if (start === -1) return ""
    const end = prompt.indexOf("\n## ", start)
    return prompt.slice(start, end === -1 ? undefined : end).replace(/\s+/g, " ")
}

const requiredPhrases: ReadonlyArray<readonly [string, string]> = [
    ["the stall threshold key", "ci_stall_minutes"],
    ["the default threshold", "(default: 20)"],
    ["run cancellation", "gh run cancel"],
    ["failed-job rerun", "gh run rerun --failed"],
    ["the attempt number cap", "attempt number below 3 (at most 2 reruns per head)"],
    ["the forge attempt number", "attempt,createdAt,startedAt"],
    ["idempotent cancel repeated each tick", "repeat it each tick until the run completes"],
    ["never rerunning an incomplete run", "Never rerun a run that has not completed"],
    ["the queued/created timestamp fallback", "otherwise from the run's queued/created timestamp"],
    ["no stall action without a timestamp", "If neither is available, take no stall action"],
    ["a fix task after the cap", "create a fix task with the run link and status"],
    ["an explicit log-unavailable reason", "state an explicit log-unavailable reason"],
    ["no coordinator log diagnosis", "does not authorize you to diagnose the logs"],
    ["dead-owner release via host evidence", "explicit terminal or not-found result from that session's OpenCode host"],
    ["fleet_status only identifying the session", "`fleet_status` only identifies the session"],
    ["unchanged ownership when liveness is unknown", "leave ownership unchanged"],
    ["reviewer redispatch for stale reviews", "redispatch the reviewer and leave the review state unchanged"],
    ["dead-owner handoff", "`fleet_handoff`"],
    ["dead-owner recover", "`fleet_recover`"],
    ["never only waiting", 'never only answer "waiting"'],
]

for (const file of promptFiles) {
    for (const [label, phrase] of requiredPhrases) {
        test(`${file} stuck-work check states ${label}`, () => {
            // Arrange
            const prompt = readPrompt(file)

            // Act
            const section = stuckWorkSection(prompt)

            // Assert
            assert.notEqual(section, "", "prompt has a Stuck-work check section")
            assert.ok(section.includes(phrase), `missing: ${phrase}`)
        })
    }

    test(`${file} runs the stuck-work check after fleet_recover`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const recover = prompt.match(/`fleet_recover` — requeue expired leases, then run the\s+Stuck-work check below\./)

        // Assert
        assert.ok(recover, "recover step points at the stuck-work check")
    })
}

test("fleet and fleet-loop prompts carry identical stuck-work sections", () => {
    // Arrange
    const [loopPrompt, foregroundPrompt] = promptFiles.map(readPrompt)

    // Act
    const loop = stuckWorkSection(loopPrompt)
    const foreground = stuckWorkSection(foregroundPrompt)

    // Assert
    assert.notEqual(loop, "", "fleet-loop prompt has a Stuck-work check section")
    assert.notEqual(foreground, "", "fleet prompt has a Stuck-work check section")
    assert.equal(foreground, loop)
})
