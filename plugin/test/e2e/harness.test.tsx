import { describe, expect, it } from "vitest"
import { existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence } from "./harness/input.ts"
import { findTextInLines } from "./harness/screen.ts"
import { SYNC_ACK, scanSyncOutput } from "./harness/sync.ts"
import { createBoardDataPort, createBoardFetch, type BoardDataPort } from "./harness/board-data.ts"
import {
    createControlEndpoint,
    createControlSocketDirectory,
    fallbackControlRoots,
    nodePtySpawnOptions,
    terminalExitFromStatus,
    type ControlDirectoryOptions,
} from "./harness/pty.ts"
import {
    encodeSupervisorExit,
    killSignalForCommand,
    parseSupervisorConfig,
    parseSupervisorExit,
    supervisorConfigFromEnv,
} from "./harness/pty-supervisor.ts"
import { supportsRealTerminalHost } from "./harness/terminal-host.ts"

describe("terminal input encoding (state-based unit tests)", () => {
    it("encodes a mouse press with the SGR M terminator", () => {
        // Arrange
        const column = 7
        const row = 3

        // Act
        const encoded = mousePressSequence(column, row)

        // Assert
        expect(encoded).toBe("\x1b[<0;7;3M")
    })

    it("encodes a mouse release with the SGR m terminator", () => {
        // Arrange
        const column = 7
        const row = 3

        // Act
        const encoded = mouseReleaseSequence(column, row)

        // Assert
        expect(encoded).toBe("\x1b[<0;7;3m")
    })

    it.each([
        ["up", "\x1b[A"],
        ["down", "\x1b[B"],
        ["left", "\x1b[D"],
        ["right", "\x1b[C"],
        ["enter", "\r"],
        ["escape", "\x1b"],
    ] as const)("encodes the %s key as its terminal escape sequence", (key, expected) => {
        // Arrange
        const namedKey = key

        // Act
        const encoded = namedKeySequence(namedKey)

        // Assert
        expect(encoded).toBe(expected)
    })

    it("rejects a mouse coordinate outside the terminal cell grid", () => {
        // Arrange
        const invalid = 0

        // Act
        let error: unknown = undefined
        try {
            mousePressSequence(invalid, 1)
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(RangeError)
    })
})

describe("terminal screen text lookup (state-based unit tests)", () => {
    it("finds the requested occurrence with 1-based cell coordinates", () => {
        // Arrange
        const lines = ["first row", "second row with Changed", "third row with Changed"]

        // Act
        const point = findTextInLines(lines, "Changed", 1)

        // Assert
        expect(point).toEqual({ column: 16, row: 3 })
    })

    it("returns undefined when the text is not on screen", () => {
        // Arrange
        const lines = ["nothing here"]

        // Act
        const point = findTextInLines(lines, "Changed")

        // Assert
        expect(point).toBeUndefined()
    })

    it("rejects an empty search string", () => {
        // Arrange
        const lines = ["row"]

        // Act
        let error: unknown = undefined
        try {
            findTextInLines(lines, "")
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(RangeError)
    })

    it("rejects a negative occurrence", () => {
        // Arrange
        const lines = ["row"]

        // Act
        let error: unknown = undefined
        try {
            findTextInLines(lines, "row", -1)
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(RangeError)
    })
})

describe("terminal frame synchronization scanning (state-based unit tests)", () => {
    it("passes ordinary output through without acknowledgments", () => {
        // Arrange
        const input = "plain output"

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "plain output", acks: 0, pending: "" })
    })

    it("strips every acknowledgment from a chunk", () => {
        // Arrange
        const input = `a${SYNC_ACK}b${SYNC_ACK}c`

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "abc", acks: 2, pending: "" })
    })

    it("strips an acknowledgment that fills the chunk", () => {
        // Arrange
        const input = SYNC_ACK

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "", acks: 1, pending: "" })
    })

    it("holds a trailing partial acknowledgment for the next chunk", () => {
        // Arrange
        const input = `tail${SYNC_ACK.slice(0, 8)}`

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "tail", acks: 0, pending: SYNC_ACK.slice(0, 8) })
    })

    it("holds a single escape byte that may begin an acknowledgment", () => {
        // Arrange
        const input = `prefix${SYNC_ACK.slice(0, 1)}`

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "prefix", acks: 0, pending: SYNC_ACK.slice(0, 1) })
    })

    it("holds a short chunk that is entirely an acknowledgment prefix", () => {
        // Arrange
        const input = SYNC_ACK.slice(0, 1)

        // Act
        const scan = scanSyncOutput(input)

        // Assert
        expect(scan).toEqual({ output: "", acks: 0, pending: input })
    })
})

describe("terminal platform support (state-based unit tests)", () => {
    it.each([
        ["darwin", true],
        ["linux", true],
        ["win32", false],
    ] as const)("reports real-terminal host support on %s as %s", (platform, expected) => {
        // Arrange
        const platformName = platform

        // Act
        const supported = supportsRealTerminalHost(platformName)

        // Assert
        expect(supported).toBe(expected)
    })
})

describe("PTY spawn options (state-based unit tests)", () => {
    const baseOptions = {
        command: "env",
        args: ["echo", "hi"],
        cwd: "workspace",
        env: { TERM: "xterm-256color", EXTRA: "value" },
        cols: 100,
        rows: 30,
    }

    it.each([
        ["darwin", false],
        ["linux", false],
        ["win32", true],
    ] as const)("selects the bundled ConPTY path on %s as %s", (platform, expected) => {
        // Arrange
        const platformName = platform

        // Act
        const spawnOptions = nodePtySpawnOptions(baseOptions, platformName)

        // Assert
        expect(spawnOptions).toEqual({
            name: "xterm-256color",
            cols: 100,
            rows: 30,
            cwd: "workspace",
            env: { TERM: "xterm-256color", EXTRA: "value" },
            ...(expected ? { useConptyDll: true } : {}),
        })
    })

    it("copies the environment so the caller's object is not mutated", () => {
        // Arrange
        const env = { TERM: "xterm-256color" }
        const options = { ...baseOptions, env }

        // Act
        const spawnOptions = nodePtySpawnOptions(options, "linux")

        // Assert
        expect(spawnOptions.env).not.toBe(env)
        expect(spawnOptions.env).toEqual(env)
    })
})

describe("PTY control socket endpoint (state-based unit tests)", () => {
    it("skips a temp root whose socket path exceeds the platform limit", () => {
        // Arrange
        const longRoot = join("/", "a".repeat(120))
        const options: ControlDirectoryOptions = {
            roots: [longRoot, join("/short")],
            createTempDirectory: (prefix) => `${prefix}abc123`,
        }

        // Act
        const result = createControlSocketDirectory(options)

        // Assert
        expect(result).toEqual({
            directory: join("/short", "ocf-pty-abc123"),
            socketPath: join("/short", "ocf-pty-abc123", "control.sock"),
        })
    })

    it("falls back to the next root when creating a temp directory fails", () => {
        // Arrange
        const failingPrefix = join("/first", "ocf-pty-")
        const options: ControlDirectoryOptions = {
            roots: [join("/first"), join("/second")],
            createTempDirectory: (prefix) => {
                if (prefix === failingPrefix) throw new Error("read-only")
                return `${prefix}abc123`
            },
        }

        // Act
        const result = createControlSocketDirectory(options)

        // Assert
        expect(result.directory).toBe(join("/second", "ocf-pty-abc123"))
    })

    it("removes an oversized temp directory and tries the next root", () => {
        // Arrange
        let calls = 0
        const removed: string[] = []
        const oversized = join("/tmp", `ocf-pty-${"x".repeat(90)}`)
        const options: ControlDirectoryOptions = {
            roots: [join("/tmp"), join("/var/tmp")],
            createTempDirectory: (prefix) => {
                calls += 1
                return calls === 1 ? oversized : `${prefix}abc123`
            },
            removeDirectory: (directory) => {
                removed.push(directory)
            },
        }

        // Act
        const result = createControlSocketDirectory(options)

        // Assert
        expect(result).toEqual({
            directory: join("/var/tmp", "ocf-pty-abc123"),
            socketPath: join("/var/tmp", "ocf-pty-abc123", "control.sock"),
        })
        expect(removed).toEqual([oversized])
    })

    it("continues after the default remover deletes an oversized temp directory", () => {
        // Arrange
        const fixtureRoot = mkdtempSync(join(tmpdir(), "ocf-pty-test-"))
        const oversized = join(fixtureRoot, `ocf-pty-${"x".repeat(90)}`)
        mkdirSync(oversized)
        writeFileSync(join(oversized, "marker"), "content")
        const firstRoot = join("/", "first")
        const secondRoot = join("/", "second")
        let calls = 0
        const options: ControlDirectoryOptions = {
            roots: [firstRoot, secondRoot],
            createTempDirectory: (prefix) => {
                calls += 1
                return calls === 1 ? oversized : `${prefix}abc123`
            },
        }

        try {
            // Act
            const result = createControlSocketDirectory(options)

            // Assert
            expect(result).toEqual({
                directory: join(secondRoot, "ocf-pty-abc123"),
                socketPath: join(secondRoot, "ocf-pty-abc123", "control.sock"),
            })
            expect(existsSync(oversized)).toBe(false)
        } finally {
            rmSync(fixtureRoot, { recursive: true, force: true })
        }
    })

    it("throws when no temp root can hold a bounded socket path", () => {
        // Arrange
        const options: ControlDirectoryOptions = {
            roots: [join("/", "a".repeat(120))],
            createTempDirectory: (prefix) => `${prefix}abc123`,
        }

        // Act
        let error: unknown = undefined
        try {
            createControlSocketDirectory(options)
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(Error)
        expect((error as Error).message).toMatch(/platform path limit/)
    })

    it.each([
        ["darwin", undefined, ["/tmp", "/var/tmp"]],
        ["linux", undefined, ["/tmp", "/var/tmp"]],
        ["win32", undefined, [join("C:\\Windows", "Temp")]],
        ["win32", "D:\\Windows", [join("D:\\Windows", "Temp")]],
    ] as const)("selects fallback temp roots for %s with system root %s", (platform, systemRoot, expected) => {
        // Arrange
        const platformName = platform
        const root = systemRoot

        // Act
        const roots = fallbackControlRoots(platformName, root)

        // Assert
        expect(roots).toEqual(expected)
    })

    it("creates a Windows named pipe control endpoint", () => {
        // Arrange
        const platform = "win32" as const

        // Act
        const endpoint = createControlEndpoint(platform)

        // Assert
        expect(endpoint.socketPath).toMatch(/^\\\\.\\pipe\\oc-fleet-pty-/)
    })

    it("treats Windows control endpoint cleanup as a no-op", () => {
        // Arrange
        const endpoint = createControlEndpoint("win32")

        // Act
        let error: unknown = undefined
        try {
            endpoint.cleanup()
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeUndefined()
    })

    it("removes the POSIX control socket directory on cleanup", () => {
        // Arrange
        const endpoint = createControlEndpoint("linux")
        const directory = dirname(endpoint.socketPath)

        // Act
        endpoint.cleanup()

        // Assert
        expect(existsSync(directory)).toBe(false)
    })
})

describe("terminal exit status mapping (state-based unit tests)", () => {
    it("maps a normal exit code", () => {
        // Arrange
        const status = { code: 42, signal: null }

        // Act
        const exit = terminalExitFromStatus(status)

        // Assert
        expect(exit).toEqual({ exitCode: 42 })
    })

    it("maps a missing code and signal to status 1", () => {
        // Arrange
        const status = { code: null, signal: null }

        // Act
        const exit = terminalExitFromStatus(status)

        // Assert
        expect(exit).toEqual({ exitCode: 1 })
    })

    it("maps a terminating signal to its numeric signal", () => {
        // Arrange
        const status = { code: null, signal: "SIGTERM" as const }

        // Act
        const exit = terminalExitFromStatus(status)

        // Assert
        expect(exit).toEqual({ exitCode: 0, signal: 15 })
    })

    it("keeps a numeric code reported with a signal", () => {
        // Arrange
        const status = { code: 5, signal: "SIGTERM" as const }

        // Act
        const exit = terminalExitFromStatus(status)

        // Assert
        expect(exit).toEqual({ exitCode: 5, signal: 15 })
    })
})

describe("PTY supervisor protocol (state-based unit tests)", () => {
    it.each([
        ["g", "SIGTERM"],
        ["f", "SIGKILL"],
        ["x", undefined],
    ] as const)("maps the %s supervisor command to %s", (command, expected) => {
        // Arrange
        const controlCommand = command

        // Act
        const signal = killSignalForCommand(controlCommand)

        // Assert
        expect(signal).toBe(expected)
    })

    it("parses the supervisor configuration payload", () => {
        // Arrange
        const config = {
            command: "env",
            args: ["echo", "hi"],
            cwd: "workspace",
            socketPath: "control.sock",
        }
        const raw = JSON.stringify(config)

        // Act
        const parsed = parseSupervisorConfig(raw)

        // Assert
        expect(parsed).toEqual(config)
    })

    it("rejects a missing supervisor configuration payload", () => {
        // Arrange
        const raw = undefined

        // Act
        let error: unknown = undefined
        try {
            parseSupervisorConfig(raw)
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(Error)
        expect((error as Error).message).toMatch(/missing PTY supervisor configuration/)
    })

    it("reads the supervisor configuration from the environment", () => {
        // Arrange
        const config = {
            command: "env",
            args: ["echo", "hi"],
            cwd: "workspace",
            socketPath: "control.sock",
        }
        const env = { OC_FLEET_PTY_SUPERVISOR: JSON.stringify(config) }

        // Act
        const parsed = supervisorConfigFromEnv(env)

        // Assert
        expect(parsed).toEqual(config)
    })

    it.each([
        ["normal", { code: 42, signal: null }, '{"code":42,"signal":null}\n'],
        ["signal", { code: null, signal: "SIGPIPE" }, '{"code":null,"signal":"SIGPIPE"}\n'],
    ] as const)("encodes a %s supervisor exit status as a newline-terminated wire line", (_name, status, expected) => {
        // Arrange
        const exitStatus = status

        // Act
        const encoded = encodeSupervisorExit(exitStatus)

        // Assert
        expect(encoded).toBe(expected)
    })

    it.each([
        ["normal", '{"code":42,"signal":null}', { code: 42, signal: null }],
        ["signal", '{"code":null,"signal":"SIGPIPE"}', { code: null, signal: "SIGPIPE" }],
    ] as const)("parses a %s supervisor exit status from a literal wire line", (_name, line, expected) => {
        // Arrange
        const wireLine = line

        // Act
        const parsed = parseSupervisorExit(wireLine)

        // Assert
        expect(parsed).toEqual(expected)
    })

    it.each([
        ["malformed JSON", "not-json"],
        ["non-object JSON", "42"],
        ["null JSON", "null"],
        ["non-numeric code", '{"code":"x","signal":null}'],
        ["non-string signal", '{"code":1,"signal":9}'],
    ] as const)("rejects a supervisor exit status with %s", (_name, line) => {
        // Arrange
        const raw = line

        // Act
        const parsed = parseSupervisorExit(raw)

        // Assert
        expect(parsed).toBeUndefined()
    })
})

type QueryCase = {
    readonly name: string
    readonly method: string
    readonly params?: Record<string, unknown>
    readonly select: (result: unknown) => unknown
    readonly expected: unknown
}

const queryCases: readonly QueryCase[] = [
    {
        name: "list",
        method: "list",
        params: {},
        select: (result) =>
            (result as { id: string; title: string; status: string }[]).map((task) => ({
                id: task.id,
                title: task.title,
                status: task.status,
            })),
        expected: [
            { id: "T-0101", title: "Backlog alpha", status: "backlog" },
            { id: "T-0102", title: "Backlog beta", status: "backlog" },
            { id: "T-0103", title: "Backlog gamma", status: "backlog" },
            { id: "T-0201", title: "Ready alpha", status: "ready" },
            { id: "T-0202", title: "Ready beta", status: "ready" },
            { id: "T-0203", title: "Ready gamma", status: "ready" },
        ],
    },
    {
        name: "status",
        method: "status",
        select: (result) => (result as { counts: { backlog: number } }).counts.backlog,
        expected: 3,
    },
    {
        name: "show by id",
        method: "show",
        params: { id: "T-0102" },
        select: (result) => (result as { id: string }).id,
        expected: "T-0102",
    },
    {
        name: "show without id",
        method: "show",
        select: (result) => (result as { id: string }).id,
        expected: "T-0101",
    },
    {
        name: "loop_status",
        method: "loop_status",
        select: (result) => (result as { ticks: number }).ticks,
        expected: 0,
    },
    {
        name: "stats",
        method: "stats",
        select: (result) => (result as { total: number }).total,
        expected: 6,
    },
    {
        name: "quota",
        method: "quota",
        select: (result) => (result as { degraded: boolean }).degraded,
        expected: false,
    },
    {
        name: "sync_status",
        method: "sync_status",
        select: (result) => (result as { link_count: number }).link_count,
        expected: 0,
    },
]

type AdapterControlCase = {
    readonly method: string
    readonly expected: Record<string, unknown>
}

const adapterControlCases: readonly AdapterControlCase[] = [
    { method: "ensure", expected: { initialized: false } },
    { method: "loop", expected: { paused: true, ticks: 7 } },
    { method: "tick", expected: { started: true } },
    { method: "pause", expected: { paused: true } },
    { method: "resume", expected: {} },
]

type PortCase = {
    readonly name: string
    readonly invoke: (port: BoardDataPort) => unknown
    readonly expected: unknown
}

const portCases: readonly PortCase[] = [
    { name: "ensure", invoke: (port) => port.ensure(), expected: { initialized: true } },
    { name: "loop", invoke: (port) => port.loop(), expected: { paused: false, ticks: 0 } },
    { name: "tick", invoke: (port) => port.tick(), expected: { started: false } },
    { name: "pause", invoke: (port) => port.pause(), expected: { paused: false } },
    { name: "resume", invoke: (port) => port.resume(), expected: {} },
    { name: "unknown call", invoke: (port) => port.call("missing"), expected: undefined },
]

type StubPortCall = {
    readonly method: string
    readonly params?: Record<string, unknown>
}

const stubListResult = [{ id: "T-0101", title: "Backlog alpha", status: "backlog" }]

function createStubBoardPort(): { port: BoardDataPort; calls: StubPortCall[] } {
    const calls: StubPortCall[] = []
    return {
        calls,
        port: {
            call(method, params) {
                calls.push(params === undefined ? { method } : { method, params })
                return stubListResult
            },
            ensure() {
                calls.push({ method: "ensure" })
                return { initialized: false }
            },
            loop() {
                calls.push({ method: "loop" })
                return { paused: true, ticks: 7 }
            },
            tick() {
                calls.push({ method: "tick" })
                return { started: true }
            },
            pause() {
                calls.push({ method: "pause" })
                return { paused: true }
            },
            resume() {
                calls.push({ method: "resume" })
                return {}
            },
        },
    }
}

describe("deterministic board data port (state-based unit tests)", () => {
    it.each(queryCases)(
        "serves the $name query from deterministic fixture data",
        ({ method, params, select, expected }) => {
            // Arrange
            const port = createBoardDataPort()

            // Act
            const result = port.call(method, params)

            // Assert
            expect(select(result)).toEqual(expected)
        },
    )

    it.each(portCases)("exposes the $name result directly on the port", ({ invoke, expected }) => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = invoke(port)

        // Assert
        expect(result).toEqual(expected)
    })
})

describe("deterministic board fetch adapter (collaboration tests)", () => {
    it("routes a call RPC request to the injected board data port", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
            method: "POST",
            body: JSON.stringify({ input: { method: "list", params: { limit: 5 } } }),
        })

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 200,
            body: {
                output: {
                    result: [{ id: "T-0101", title: "Backlog alpha", status: "backlog" }],
                },
            },
        })
        expect(calls).toEqual([{ method: "list", params: { limit: 5 } }])
    })

    it.each(adapterControlCases)(
        "routes the $method RPC control method to the injected board data port",
        async ({ method, expected }) => {
            // Arrange
            const { port, calls } = createStubBoardPort()
            const fetch = createBoardFetch(port)

            // Act
            const response = await fetch(`http://tui-host.test/api/rpc/oc-fleet/${method}`, {
                method: "POST",
                body: JSON.stringify({ input: {} }),
            })

            // Assert
            expect({ status: response.status, body: await response.json() }).toEqual({
                status: 200,
                body: { output: expected },
            })
            expect(calls).toEqual([{ method }])
        },
    )

    it("accepts a URL fetch input", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch(new URL("http://tui-host.test/api/rpc/oc-fleet/ensure"))

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 200,
            body: { output: { initialized: false } },
        })
        expect(calls).toEqual([{ method: "ensure" }])
    })

    it("accepts a Request fetch input", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch(new Request("http://tui-host.test/api/rpc/oc-fleet/tick"))

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 200,
            body: { output: { started: true } },
        })
        expect(calls).toEqual([{ method: "tick" }])
    })

    it("returns 404 for a path outside the RPC prefix", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/not-rpc")

        // Assert
        expect(response.status).toBe(404)
        expect(calls).toEqual([])
    })

    it("returns 404 for an unknown RPC method", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/unknown", {
            method: "POST",
            body: JSON.stringify({ input: {} }),
        })

        // Assert
        expect(response.status).toBe(404)
        expect(calls).toEqual([])
    })
})
