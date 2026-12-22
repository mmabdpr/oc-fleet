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
    ["the default threshold", "default: 20 minutes"],
    ["run cancellation", "gh run cancel"],
    ["failed-job rerun", "gh run rerun --failed"],
    ["the retry cap per head", "at most 2 times per PR head SHA"],
    ["a fix task after the cap", "After the cap, create a fix task"],
    ["a retry ledger of board attachments", "text attachments on the delivered task, written with `fleet_attach_file`"],
    ["the ledger works while in review", "attachments work while the task is in `review`"],
    ["ledger entries naming run, attempt, and phase", "record the run ID, that attempt number, and the phase"],
    ["the forge run-attempt number", "`<attempt>` is the forge run-attempt number"],
    ["reading the ledger before retrying", "Read the ledger with `fleet_attachments` and `fleet_open_attachment`"],
    ["reconciling only the current head and attempt", "only entries for the current PR head SHA whose attempt matches the run's current forge attempt"],
    ["checking forge state before repeating a step", "check the forge state before repeating any step"],
    ["handling a rejected command", "A rejected command leaves its entry in place to be retried next tick"],
    ["handling an unsent cancel", "Phase `cancel requested` may be unsent"],
    ["handling an already-started rerun", "the rerun already started"],
    ["never a second rerun for one attempt", "Never issue a second rerun for the same attempt"],
    ["non-blocking cancellation", "Do not block the tick waiting for the cancellation"],
    ["the queued/created timestamp fallback", "otherwise from the run's queued/created timestamp"],
    ["no stall action without a timestamp", "If neither timestamp is available, take no stall action"],
    ["a completed-run check before logs", "Check that the run has completed first"],
    ["an explicit log-unavailable reason", "an explicit log-unavailable reason"],
    ["no coordinator log diagnosis", "does not authorize you to diagnose the logs"],
    ["handoff limited to confirmed-dead owners", "recorded owner session is confirmed dead"],
    ["fleet_status only identifying the owner session", "Use `fleet_status` only to identify the owner session"],
    ["an explicit host terminal or not-found result", "explicit terminal or not-found result from that session's OpenCode host"],
    ["unchanged ownership when liveness is unknown", "leave ownership unchanged"],
    ["reviewer redispatch for stale reviews", "redispatch the reviewer and leave the review state unchanged"],
    ["the failed job log command", "gh run view <run-id> --log-failed"],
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
