import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import { loopRestartToast } from "../src/loop-restart.ts"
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
    ["a safe slash command", "Run /fleet resume to continue.", "Run /fleet resume to continue."],
    ["a quoted slash command", "Use `/fleet restart-loop` to replace it.", "Use `/fleet restart-loop` to replace it."],
    ["a path below a fleet-named directory", "cannot read /fleet/config.json", FALLBACK],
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

function restartTableRows(docs: string): Map<string, string> {
    const section = docs.slice(docs.indexOf("### Restarting from the board"), docs.indexOf("## Test coverage"))
    const rows = new Map<string, string>()
    for (const line of section.split("\n")) {
        if (!line.startsWith("| `")) continue
        const cells = line
            .split("|")
            .slice(1, -1)
            .map((cell) => cell.trim())
        const results = cells[0].split(",").map((value) => value.replaceAll("`", "").trim())
        for (const result of results) rows.set(result, cells[1])
    }
    return rows
}

function plainCell(cell: string | undefined): string {
    return (cell ?? "").replaceAll("`", "")
}

function mockupCommands(mockup: string): Array<{ group: string; label: string }> {
    const block = mockup.slice(mockup.indexOf("function commands()"), mockup.indexOf("function palette()"))
    return [...block.matchAll(/c\('([^']*)',(?:S\.paused\?'([^']*)':'([^']*)'|'([^']*)')/g)].map((match) => ({
        group: match[1],
        label: match[2] ? `${match[2]} / ${match[3]}` : match[4],
    }))
}

function mockupLoopMenuLabels(mockup: string): string[] {
    const block = mockup.slice(mockup.indexOf("loop:()=>menu(a,[["), mockup.indexOf("capacity:()=>pop"))
    return [...block.matchAll(/\['([^']+)'/g)].map(([, label]) => label)
}

function mockupRestartHandler(mockup: string): string {
    return mockup.slice(mockup.indexOf("function restart()"), mockup.indexOf("function modal("))
}

test("loop pause and resume docs restart table matches the product restart toast contract", () => {
    // Arrange
    const docs = readFileSync(new URL("../../docs/loop-pause-resume.md", import.meta.url), "utf8")

    // Act
    const rows = restartTableRows(docs)

    // Assert
    assert.equal(plainCell(rows.get("failed")), loopRestartToast({ action: "failed" }).text)
    assert.equal(plainCell(rows.get("config-error")), loopRestartToast({ action: "config-error" }).text)
    assert.equal(plainCell(rows.get("already_replaced")), loopRestartToast({ action: "already_replaced" }).text)
    assert.equal(plainCell(rows.get("busy")), loopRestartToast({ action: "busy" }).text)
    assert.equal(plainCell(rows.get("no_session")), loopRestartToast({ action: "no_session" }).text)
    const restarted = rows.get("restarted") ?? ""
    const restartedText = loopRestartToast({ action: "restarted" }).text
    const retiredText = loopRestartToast({ action: "restarted", retirement_failed: true }).text
    assert.ok(restarted.includes(restartedText))
    assert.ok(retiredText.startsWith(restartedText))
    assert.ok(restarted.includes(retiredText.slice(restartedText.length).trim()))
})

test("loop pause and resume docs publish the restart control labels", () => {
    // Arrange
    const docs = readFileSync(new URL("../../docs/loop-pause-resume.md", import.meta.url), "utf8")

    // Act
    const section = docs.slice(docs.indexOf("### Restarting from the board"), docs.indexOf("## Test coverage"))

    // Assert
    assert.ok(section.includes("**Restart Fleet loop…**"))
    assert.ok(section.includes("`[ restart loop ]`"))
    assert.ok(section.includes("**Fleet: Restart Fleet loop**"))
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
    const commands = mockupCommands(mockup)
    const loopMenu = mockupLoopMenuLabels(mockup)
    const restart = mockupRestartHandler(mockup)

    // Assert
    assert.ok(loopMenu.includes("Restart Fleet loop…"))
    assert.ok(loopMenu.includes("Open Fleet loop"))
    assert.equal(loopMenu.includes("Open loop"), false)
    const loopCommands = commands.filter((command) => command.group === "Loop").map((command) => command.label)
    assert.deepEqual(loopCommands, ["Run tick", "Resume loop / Pause loop", "Restart Fleet loop", "Open Fleet loop"])
    assert.ok(restart.includes("Restart the Fleet loop?"))
    assert.ok(restart.includes("Restart Fleet loop"))
    assert.ok(restart.includes("Fleet loop restarted."))
    assert.equal(restart.includes("S.paused"), false, "restart must preserve the paused state")
    assert.equal(mockup.includes("background loop session"), false)
    assert.equal(mockup.includes("loop session"), false)
})
