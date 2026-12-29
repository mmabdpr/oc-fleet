import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { publicText } from "../src/public-copy.ts"
import { loadPsychoscript, psychoscriptPath, type BoardModelModule } from "./support/psychoscript.ts"

// Test kind: state-based unit and contract tests for the shared public copy
// sanitizer. Both the TypeScript copy and the standalone GUI copy are driven
// with the same table so no user-facing sink can drift.

const guiModel = loadPsychoscript<BoardModelModule & { publicText(raw: unknown, fallback: string): string }>(
    psychoscriptPath("board-model.js"),
)

const FALLBACK = "Check the Fleet log for details."

const cases: ReadonlyArray<readonly [string, unknown, string]> = [
    ["a safe sentence", "  backup store not initialized; retry  ", "backup store not initialized; retry"],
    ["a safe pause reason", "peak hours (01:00-04:00 UTC)", "peak hours (01:00-04:00 UTC)"],
    [
        "the actionable timeout copy",
        'Fleet request "ensure" did not finish within 30 seconds, so the panel stopped waiting for it. ' +
            "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart.",
        'Fleet request "ensure" did not finish within 30 seconds, so the panel stopped waiting for it. ' +
            "Choose Retry. If this keeps happening, restart OpenCode so the Fleet engine can restart.",
    ],
    [
        "the fixed restart failure copy",
        "Fleet loop restart failed. Check Fleet loop status, then try again.",
        "Fleet loop restart failed. Check Fleet loop status, then try again.",
    ],
    ["empty text", "   ", FALLBACK],
    ["missing text", undefined, FALLBACK],
    ["null text", null, FALLBACK],
    ["a session id", "session ses_abc123 could not be opened", FALLBACK],
    ["an absolute path", "open /Users/dev/project failed", FALLBACK],
    ["an absolute path in brackets", "open [/tmp/project] failed", FALLBACK],
    ["a root-relative path", "no board under /repo", FALLBACK],
    ["a home path", "cannot read ~/project/board", FALLBACK],
    ["a windows path", "cannot read C:\\Users\\dev\\project", FALLBACK],
    ["a windows forward-slash path", "cannot read C:/Users/dev/project", FALLBACK],
    ["a windows forward-slash drive root", "cannot open C:/", FALLBACK],
    ["a windows UNC path", "cannot read \\\\server\\share\\project", FALLBACK],
    ["a unicode absolute path", "cannot read /проект/файл", FALLBACK],
    ["an internal fleet path", "cannot read .fleet/board.sqlite3", FALLBACK],
    ["an internal fleet path in brackets", "cannot read [.fleet]", FALLBACK],
    ["an internal fleet path before punctuation", "cannot read .fleet, then retry", FALLBACK],
    ["an internal fleet path at a sentence end", "the board lives under .fleet.", FALLBACK],
    ["a stack frame", "Error: boom\n    at run (/repo/src/app.ts:12:3)", FALLBACK],
    ["a stack frame without a source extension", "Error: boom\n    at run (native:12:3)", FALLBACK],
    ["a source location", "failed in plugin/src/app.ts:12:3", FALLBACK],
    ["an internal tool name", "run fleet_status and retry", FALLBACK],
    ["an engine error", "oc-fleet engine timed out on status", FALLBACK],
    ["an engine busy status", "engine busy with deliver, retry when it finishes", FALLBACK],
    ["an rpc error name", "plugin.engine.rpc_failed", FALLBACK],
    ["an rpc failure", "rpc failed while reading status", FALLBACK],
    ["a sqlite error", "SQLite database is locked", FALLBACK],
    ["an http status", "fleet call status failed (HTTP 500)", FALLBACK],
    ["an http status line", "HTTP 503 from the host", FALLBACK],
    ["a client status diagnostic", "UnexpectedStatus: 503", FALLBACK],
    ["a status code with a reason phrase", "401 Unauthorized", FALLBACK],
    ["a server status phrase in a sentence", "sync failed: 503 Service Unavailable", FALLBACK],
    ["a stale loop session phrase", "the background loop session is missing", FALLBACK],
    ["safe copy that starts with At", "At capacity; try again later.", "At capacity; try again later."],
    ["safe copy with a numeric timeout", "retry after 503 seconds", "retry after 503 seconds"],
    ["an unexpected number", 7, FALLBACK],
    ["an unexpected object", {}, FALLBACK],
]

for (const [name, raw, expected] of cases) {
    test(`publicText keeps only public copy for ${name}`, () => {
        // Arrange
        const input = raw
        const fallback = FALLBACK

        // Act
        const actual = publicText(input, fallback)

        // Assert
        assert.equal(actual, expected)
    })
}

for (const [name, raw, expected] of cases) {
    test(`GUI publicText mirrors the shared contract for ${name}`, () => {
        // Arrange
        const input = raw
        const fallback = FALLBACK

        // Act
        const actual = guiModel.publicText(input, fallback)

        // Assert
        assert.equal(actual, expected)
        assert.equal(actual, publicText(input, fallback))
    })
}

test("publicText uses the caller fallback whenever raw text is hidden", () => {
    // Arrange
    const raw = "session ses_abc123 failed"
    const fallback = "Nothing to show."

    // Act
    const actual = publicText(raw, fallback)

    // Assert
    assert.equal(actual, "Nothing to show.")
})

test("loop pause and resume docs publish the restart copy and labels", () => {
    // Arrange
    const docs = readFileSync(new URL("../../docs/loop-pause-resume.md", import.meta.url), "utf8")

    // Act
    const expected = [
        "**Fleet: Restart Fleet loop**",
        "`restarted` | `Fleet loop restarted.`",
        "`already_replaced` | `Fleet loop already replaced. Nothing was changed.`",
        "`busy` | `Another Fleet loop operation is running. Try again.`",
        "`no_session` | `No Fleet loop is running. Run a tick first.`",
        "`failed`, `config-error` | `Fleet loop restart failed. Check Fleet loop status, then try again.`",
    ]

    // Assert
    for (const text of expected) assert.ok(docs.includes(text), `docs should mention ${text}`)
})

test("loop pause and resume docs describe the stale-view safeguard without the loop session alias", () => {
    // Arrange
    const docs = readFileSync(new URL("../../docs/loop-pause-resume.md", import.meta.url), "utf8")

    // Act
    const section = docs.slice(docs.indexOf("### Restarting from the board"), docs.indexOf("## Test coverage"))

    // Assert
    assert.ok(section.includes("stale view cannot replace a newer Fleet loop"))
    assert.equal(section.includes("loop session"), false)
})

test("loop pause and resume docs use Fleet loop wording across restart and fencing guidance", () => {
    // Arrange
    const docs = readFileSync(new URL("../../docs/loop-pause-resume.md", import.meta.url), "utf8")

    // Act
    const restartSection = docs.slice(
        docs.indexOf("## Restarting the Fleet loop"),
        docs.indexOf("### Restarting from the board"),
    )

    // Assert
    assert.ok(restartSection.includes("### Fencing the retired Fleet loop"))
    assert.ok(restartSection.includes("session ID"))
    assert.equal(docs.includes("loop session"), false)
})

test("visual baseline review note records the error fallback and canonical Fleet loop help wording", () => {
    // Arrange
    const manifest = JSON.parse(
        readFileSync(new URL("./e2e/visual/baselines/review.json", import.meta.url), "utf8"),
    ) as { note: string }

    // Act
    const note = manifest.note

    // Assert
    assert.match(note, /error/i)
    assert.match(note, /help/i)
    assert.match(note, /Fleet loop/)
})

test("panel mockup uses the reviewed Fleet loop restart copy", () => {
    // Arrange
    const mockup = readFileSync(new URL("../../docs/design/fleet-panel-mockup.html", import.meta.url), "utf8")

    // Act
    const stale = ["background loop session", "loop session", "Open Fleet loop", "Restart loop…", "Restart loop<"]

    // Assert
    assert.ok(mockup.includes("Restart Fleet loop"))
    assert.ok(mockup.includes("Opens the Fleet loop"))
    assert.equal(mockup.includes("S.paused=false"), false, "restart must preserve the paused state")
    for (const text of stale) assert.equal(mockup.includes(text), false, `mockup should not mention ${text}`)
})
