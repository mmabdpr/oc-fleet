import assert from "node:assert/strict"
import test from "node:test"
import { createLoadingLog } from "../src/loading-log.ts"
import { defineFilesystemContracts, memoryFilesystem } from "./contracts/filesystem.ts"

defineFilesystemContracts()

test("resolves the per-project loading log path", () => {
    // Arrange
    const log = createLoadingLog(memoryFilesystem().filesystem)

    // Act
    const path = log.path("/workspace/sample-project")

    // Assert
    assert.equal(path, "/workspace/sample-project/.fleet/logs/loading.jsonl")
})

test("writes one JSONL event at the project loading log path", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const memory = memoryFilesystem()
    const log = createLoadingLog(memory.filesystem)

    // Act
    const path = log.append(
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

    // Assert
    assert.equal(path, "/workspace/sample-project/.fleet/logs/loading.jsonl")
    assert.deepEqual(memory.mkdirs, ["/workspace/sample-project/.fleet/logs"])
    const lines = (memory.files.get(path) ?? "").trim().split("\n")
    assert.equal(lines.length, 1)
    const entry = JSON.parse(lines[0]) as Record<string, unknown>
    assert.equal(entry.ts, "2026-12-08T12:00:00.000Z")
    assert.equal(entry.event, "gui_refresh_start")
    assert.equal(entry.root, root)
    assert.equal(entry.session, "ses_test")
    assert.equal(entry.method, "board_tasks")
    assert.equal(entry.duration_ms, 12)
    assert.equal(entry.ok, true)
    assert.equal(entry.rows, 3)
    assert.deepEqual(entry.counts, { ready: 2, doing: 1 })
})

test("appends to an existing active file below the size limit", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const path = "/workspace/sample-project/.fleet/logs/loading.jsonl"
    const memory = memoryFilesystem({ files: { [path]: '{"event":"one"}\n' } })
    const log = createLoadingLog(memory.filesystem)

    // Act
    log.append(root, "two", { count: 2 })

    // Assert
    const lines = (memory.files.get(path) ?? "").trim().split("\n")
    assert.equal(lines.length, 2)
    assert.match(lines[0], /"event":"one"/)
    assert.match(lines[1], /"event":"two"/)
    assert.equal(memory.files.has(`${path}.1`), false)
})

test("rotates the active file when the next event exceeds the limit", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const path = "/workspace/sample-project/.fleet/logs/loading.jsonl"
    const memory = memoryFilesystem({
        files: {
            [path]: '{"event":"two"}\n',
            [`${path}.1`]: "stale",
        },
    })
    const log = createLoadingLog(memory.filesystem)

    // Act
    log.append(root, "three", { count: 3 }, { maxBytes: 10 })

    // Assert
    const rotated = memory.files.get(`${path}.1`) ?? ""
    const active = memory.files.get(path) ?? ""
    assert.equal(rotated, '{"event":"two"}\n')
    assert.doesNotMatch(rotated, /"event":"three"/)
    assert.match(active, /"event":"three"/)
    assert.doesNotMatch(active, /"event":"two"/)
})

test("redacts secrets and full prompt/body payloads", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const memory = memoryFilesystem()
    const log = createLoadingLog(memory.filesystem)

    // Act
    const path = log.append(root, "engine_error", {
        token: "ghp_abcdefghijklmnopqrstuvwxyz123456",
        error: "authorization=Bearer abcdefghijklmnopqrstuvwxyz token=super-secret",
        prompt: "full user prompt",
        body: "full issue body",
        command: "opencode run --token glpat-abcdefghijklmnop",
    })

    // Assert
    const entry = JSON.parse((memory.files.get(path) ?? "").trim()) as Record<string, unknown>
    assert.equal(entry.token, "[redacted]")
    assert.equal(entry.prompt, "[redacted]")
    assert.equal(entry.body, "[redacted]")
    assert.equal(entry.command, "[redacted]")
    assert.doesNotMatch(String(entry.error), /super-secret|abcdefghijklmnop/)
    assert.match(String(entry.error), /\[redacted\]/)
})

test("sanitizes nested payloads and bounds log values", () => {
    // Arrange
    const root = "/workspace/sample-project"
    const memory = memoryFilesystem()
    const log = createLoadingLog(memory.filesystem)

    // Act
    const path = log.append(root, "e".repeat(200), {
        skip: undefined,
        big: 10n,
        symbol: Symbol("fleet"),
        emptySymbol: Symbol(),
        fn: () => {},
        deep: [[[["deep"]]]],
        list: Array.from({ length: 25 }, (_, index) => index),
        long: "z".repeat(450),
        nil: null,
        ok: false,
        count: 7,
        env: { SECRET: "value" },
    })

    // Assert
    const entry = JSON.parse((memory.files.get(path) ?? "").trim()) as Record<string, unknown>
    assert.equal("skip" in entry, false)
    assert.equal(entry.big, "10")
    assert.equal(entry.symbol, "fleet")
    assert.equal(entry.emptySymbol, "symbol")
    assert.equal(entry.fn, "[unserializable]")
    assert.deepEqual(entry.deep, [[[["[truncated]"]]]])
    assert.deepEqual(
        entry.list,
        Array.from({ length: 20 }, (_, index) => index),
    )
    assert.equal(String(entry.long).length, 401)
    assert.match(String(entry.long), /…$/)
    assert.equal(entry.nil, null)
    assert.equal(entry.ok, false)
    assert.equal(entry.count, 7)
    assert.equal(entry.env, "[redacted]")
    assert.equal(String(entry.event).length, 121)
})

test("logging failures never throw and still return the diagnostic path", () => {
    // Arrange
    const root = "/workspace/blocked-project"
    const memory = memoryFilesystem({ failMkdir: true })
    const log = createLoadingLog(memory.filesystem)

    // Act
    const path = log.append(root, "broken")

    // Assert
    assert.equal(path, "/workspace/blocked-project/.fleet/logs/loading.jsonl")
    assert.equal(memory.files.has(path), false)
})
