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
    return prompt.slice(start, end === -1 ? undefined : end)
}

const requiredPhrases: ReadonlyArray<readonly [string, string]> = [
    ["the stall threshold key", "ci_stall_minutes"],
    ["the default threshold", "default: 20 minutes"],
    ["run cancellation", "gh run cancel"],
    ["failed-job rerun", "gh run rerun --failed"],
    ["the retry cap per head", "at most 2 times per PR head SHA"],
    ["a fix task with log evidence", "create a fix task whose evidence is the job log"],
    ["a durable retry record on the board", "`ci-retry <attempt> of 2 for <PR> at <head SHA>`"],
    ["reading the retry record before retrying", "read the retry record for this PR and head SHA"],
    ["non-blocking cancellation confirmation", "do not block the tick waiting for the cancellation"],
    ["rerun only after cancellation completes", "only then run\n     `gh run rerun --failed <run-id>`"],
    ["unavailable log fallback", "attach the available job log and the cancellation status"],
    ["handoff limited to doing tasks", "A task in `doing` whose owner session is not running"],
    ["reviewer redispatch for stale reviews", "redispatch the reviewer and leave the review state unchanged"],
    ["the failed job log command", "gh run view <run-id> --log-failed"],
    ["dead-owner handoff", "`fleet_handoff`"],
    ["dead-owner recover", "`fleet_recover`"],
    ["never only waiting", 'never\n   only answer "waiting"'],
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
