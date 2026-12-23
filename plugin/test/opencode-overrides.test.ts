// Test kinds: state-based unit tests for the pure override detection and
// JSONC handling, plus a contract-style test of the reader over an in-memory
// implementation of the owned filesystem port.
import assert from "node:assert/strict"
import test from "node:test"
import { resolveAgentModels } from "../src/loop-session.ts"
import {
    detectOverrides,
    formatSessionModel,
    globalConfigDirs,
    readOpenCodeOverrides,
    stripJsonc,
} from "../src/opencode-overrides.ts"
import type { PluginFilesystem } from "../src/ports.ts"

const ROUTING = resolveAgentModels(
    JSON.stringify({
        agent_models: {
            fleet: "p/fleet-model",
            "fleet-loop": "p/loop-model#fast",
            worker: "p/worker-model",
            verifier: "p/verifier-model",
            scout: "p/scout-model",
        },
    }),
)

function memoryFilesystem(files: Record<string, string>): PluginFilesystem {
    return {
        join: (...segments: string[]) => segments.join("/"),
        exists: (path: string) => path in files,
        read: (path: string | URL) => files[String(path)],
    } as unknown as PluginFilesystem
}

const ENVIRONMENT = { env: {}, home: "/home/u" }

test("stripJsonc removes comments and trailing commas but keeps string content", () => {
    // Arrange
    const text = '{ // line\n "a": "x//y\\"z", /* block */ "b": [1,], }'

    // Act
    const parsed = JSON.parse(stripJsonc(text))

    // Assert
    assert.deepEqual(parsed, { a: 'x//y"z', b: [1] })
})

test("stripJsonc keeps a dangling escape at the end of input", () => {
    // Arrange / Act
    const stripped = stripJsonc('"abc\\')

    // Assert
    assert.equal(stripped, '"abc\\')
})

test("stripJsonc tolerates an unterminated block comment", () => {
    // Arrange / Act
    const stripped = stripJsonc('{"a":1} /* open')

    // Assert
    assert.equal(stripped.trim(), '{"a":1}')
})

test("globalConfigDirs honors XDG_CONFIG_HOME and OPENCODE_CONFIG_DIR", () => {
    // Arrange
    const filesystem = memoryFilesystem({})

    // Act
    const defaults = globalConfigDirs(ENVIRONMENT, filesystem)
    const custom = globalConfigDirs(
        { env: { XDG_CONFIG_HOME: "/xdg", OPENCODE_CONFIG_DIR: "/custom" }, home: "/h" },
        filesystem,
    )

    // Assert
    assert.deepEqual(defaults, ["/home/u/.config/opencode"])
    assert.deepEqual(custom, ["/xdg/opencode", "/custom"])
})

test("readOpenCodeOverrides finds global and project pins and reports unreadable files", () => {
    // Arrange
    const filesystem = memoryFilesystem({
        "/home/u/.config/opencode/opencode.jsonc":
            '{ // pin\n "agent": { "fleet-worker": { "model": "g/worker" }, "other": {"model": "x"} } }',
        "/proj/opencode.json": '{ "agent": { "fleet-scout": { "model": "p/scout-model" }, "fleet": {} } }',
        "/proj/opencode.jsonc": "{ not json",
    })

    // Act
    const scan = readOpenCodeOverrides(filesystem, "/proj", ENVIRONMENT)

    // Assert
    assert.deepEqual(scan.overrides, [
        { role: "worker", model: "g/worker", sourcePath: "/home/u/.config/opencode/opencode.jsonc" },
        { role: "scout", model: "p/scout-model", sourcePath: "/proj/opencode.json" },
    ])
    assert.equal(scan.unreadable.length, 1)
    assert.equal(scan.unreadable[0].sourcePath, "/proj/opencode.jsonc")
})

test("readOpenCodeOverrides skips files without an agent section and non-object roots", () => {
    // Arrange
    const filesystem = memoryFilesystem({
        "/home/u/.config/opencode/opencode.json": '{"theme":"x"}',
        "/proj/opencode.json": "null",
        "/proj/opencode.jsonc": '{"agent": 3}',
    })

    // Act
    const scan = readOpenCodeOverrides(filesystem, "/proj", ENVIRONMENT)

    // Assert
    assert.deepEqual(scan, { overrides: [], unreadable: [] })
})

test("readOpenCodeOverrides reports non-Error read failures", () => {
    // Arrange
    const filesystem = {
        join: (...segments: string[]) => segments.join("/"),
        exists: (path: string) => path === "/proj/opencode.json",
        read: () => {
            throw "denied"
        },
    } as unknown as PluginFilesystem

    // Act
    const scan = readOpenCodeOverrides(filesystem, "/proj", ENVIRONMENT)

    // Assert
    assert.deepEqual(scan.unreadable, [{ sourcePath: "/proj/opencode.json", error: "denied" }])
})

test("formatSessionModel renders the provider, model, and optional variant", () => {
    // Arrange / Act / Assert
    assert.equal(formatSessionModel({ providerID: "p", id: "m" }), "p/m")
    assert.equal(formatSessionModel({ providerID: "p", id: "m", variant: "v" }), "p/m#v")
})

test("detectOverrides is clean when every pin equals the fleet configuration", () => {
    // Arrange
    const scan = { overrides: [{ role: "worker" as const, model: "p/worker-model", sourcePath: "/g" }], unreadable: [] }

    // Act
    const report = detectOverrides(ROUTING, scan)

    // Assert
    assert.equal(report.clean, true)
    assert.deepEqual(report.conflicts, [])
    assert.equal(report.roles.find((role) => role.role === "fleet-loop")!.effective, "p/loop-model#fast")
})

test("detectOverrides reports a differing pin with its source and keeps the fleet model effective", () => {
    // Arrange
    const scan = {
        overrides: [{ role: "worker" as const, model: "g/other", sourcePath: "/g/opencode.jsonc" }],
        unreadable: [{ sourcePath: "/p/opencode.json", error: "bad" }],
    }

    // Act
    const report = detectOverrides(ROUTING, scan)

    // Assert
    assert.equal(report.clean, false)
    assert.equal(report.roles.find((role) => role.role === "worker")!.effective, "p/worker-model")
    assert.deepEqual(report.conflicts, [
        { source_path: "/g/opencode.jsonc", model: "g/other", role: "worker" },
        { source_path: "/p/opencode.json", error: "bad" },
    ])
})
