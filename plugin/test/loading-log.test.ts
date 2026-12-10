import assert from "node:assert/strict"
import { mkdtempSync, readFileSync, rmSync, statSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import test from "node:test"
import { appendLoadingLog, loadingLogPath } from "../src/loading-log.ts"

test("writes one JSONL event at the project loading log path", () => {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-log-"))
    try {
        const path = appendLoadingLog(
            root,
            "gui_refresh_start",
            {
                session: "ses_test",
                method: "board_tasks",
                duration_ms: 12,
                ok: true,
                rows: 3,
                counts: { ready: 2, doing: 1 },
            },
            { now: new Date("2026-12-08T12:00:00.000Z") },
        )

        assert.equal(path, resolve(root, ".fleet/logs/loading.jsonl"))
        assert.equal(loadingLogPath(root), path)
        const lines = readFileSync(path, "utf8").trim().split("\n")
        assert.equal(lines.length, 1)
        const entry = JSON.parse(lines[0]) as Record<string, unknown>
        assert.equal(entry.ts, "2026-12-08T12:00:00.000Z")
        assert.equal(entry.event, "gui_refresh_start")
        assert.equal(entry.root, resolve(root))
        assert.equal(entry.session, "ses_test")
        assert.equal(entry.method, "board_tasks")
        assert.equal(entry.duration_ms, 12)
        assert.equal(entry.ok, true)
        assert.equal(entry.rows, 3)
        assert.deepEqual(entry.counts, { ready: 2, doing: 1 })
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("redacts secrets and full prompt/body payloads", () => {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-log-"))
    try {
        const path = appendLoadingLog(root, "engine_error", {
            token: "ghp_abcdefghijklmnopqrstuvwxyz123456",
            error: "authorization=Bearer abcdefghijklmnopqrstuvwxyz token=super-secret",
            prompt: "full user prompt",
            body: "full issue body",
            command: "opencode run --token glpat-abcdefghijklmnop",
        })
        const entry = JSON.parse(readFileSync(path, "utf8").trim()) as Record<string, unknown>
        assert.equal(entry.token, "[redacted]")
        assert.equal(entry.prompt, "[redacted]")
        assert.equal(entry.body, "[redacted]")
        assert.equal(entry.command, "[redacted]")
        assert.doesNotMatch(String(entry.error), /super-secret|abcdefghijklmnop/)
        assert.match(String(entry.error), /\[redacted\]/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("rotates the active file when the next event exceeds the limit", () => {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-log-"))
    try {
        const path = appendLoadingLog(root, "one", { count: 1 }, { maxBytes: 180 })
        appendLoadingLog(root, "two", { count: 2 }, { maxBytes: 180 })
        appendLoadingLog(root, "three", { count: 3 }, { maxBytes: 180 })

        assert.equal(statSync(path).size > 0, true)
        const rotated = readFileSync(`${path}.1`, "utf8")
        assert.match(rotated, /"event":"two"/)
        assert.doesNotMatch(rotated, /"event":"three"/)
        assert.match(readFileSync(path, "utf8"), /"event":"three"/)
        assert.doesNotMatch(readFileSync(path, "utf8"), /"event":"one"/)
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})
