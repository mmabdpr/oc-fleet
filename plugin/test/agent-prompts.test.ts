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
    ["a fix task after the cap", "After the cap, create a fix task"],
    ["a retry ledger of board attachments", "text attachments on the\n   delivered task, written with `fleet_attach_file`"],
    ["the ledger works while in review", "attachments work while the\n   task is in `review`"],
    ["ledger entries naming run, attempt, and phase", "record the run ID, the attempt\n   number, and the phase (`cancel requested` or `rerun requested`)"],
    ["reading the ledger before retrying", "Read the\n   ledger with `fleet_attachments` and `fleet_open_attachment`"],
    ["reconciling cancellations before new stalls", "Reconcile first, before detecting new stalls"],
    ["non-blocking cancellation", "Do not block the tick waiting for the\n     cancellation"],
    ["rerun after a completed cancellation", "run `gh run rerun --failed <run-id>` and record phase\n     `rerun requested`"],
    ["a completed-run check before logs", "Check\n     that the run has completed first"],
    ["an explicit log-unavailable reason", "an explicit\n     log-unavailable reason"],
    ["no coordinator log diagnosis", "does not authorize you\n     to diagnose the logs"],
    ["handoff limited to confirmed-dead owners", "recorded owner session is confirmed\n   dead"],
    ["authoritative owner liveness", "authoritative host status, such as the in-flight owner and\n   session information in `fleet_status`"],
    ["unchanged ownership when liveness is unknown", "If liveness is unknown, leave ownership unchanged"],
    ["reviewer redispatch for stale reviews", "redispatch\n   the reviewer and leave the review state unchanged"],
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
