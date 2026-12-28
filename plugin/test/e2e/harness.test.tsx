import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { JSDOM } from "jsdom"
import { spawnSync } from "node:child_process"
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence } from "./harness/input.ts"
import { findTextInLines } from "./harness/screen.ts"
import { SYNC_ACK, scanSyncOutput } from "./harness/sync.ts"
import {
    boardRpcOutput,
    createBoardDataPort,
    createBoardFetch,
    createRichDetailPort,
    createWorkflowBoardPort,
    type BoardDataPort,
    type WorkflowBoardSnapshot,
} from "./harness/board-data.ts"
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
import { UI_ISOLATION_CHANNEL_ENV, UI_ISOLATION_RUN_ENV } from "./harness/runtime-isolation.ts"
import { permitUiExecutionGuard, UI_ISOLATION_ENV } from "./harness/ui-execution-guard.ts"
import {
    applyViewport,
    cleanupBrowserHost,
    desktopGuiTimeouts,
    DesktopGuiHostUnavailableError,
    findChromeExecutable,
    findPageWebSocketUrl,
    isExecutableFile,
    launchChromeGuiHost,
    probeCdpTargets,
    removeProfileDirectory,
    supportsRealDesktopGuiHost,
    terminateProcess,
    waitForPageTarget,
    type BrowserHostCleanup,
    type CdpTarget,
    type ChromeHostOptions,
    type DesktopGuiHost,
    type TerminableProcess,
} from "./harness/chrome-host.ts"
import { startPluginHostServer, type PluginHostServer } from "./harness/plugin-host-server.ts"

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

interface QueryCase {
    readonly name: string
    readonly method: string
    readonly params?: Record<string, unknown>
    readonly select: (result: unknown) => unknown
    readonly expected: unknown
}

const queryCases: readonly QueryCase[] = [
    {
        name: "ensure",
        method: "ensure",
        params: {},
        select: (result) => result,
        expected: {
            ok: true,
            root: "/repo",
            initialized: true,
            version: "1.0.0",
            protocol: 4,
            restarted: false,
        },
    },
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
            {
                id: "T-0103",
                title: "Backlog gamma with an intentionally long descriptive title",
                status: "backlog",
            },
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

interface AdapterControlCase {
    readonly method: string
    readonly expected: Record<string, unknown>
}

const adapterControlCases: readonly AdapterControlCase[] = [
    { method: "ensure", expected: { initialized: false } },
    { method: "loop", expected: { paused: true, ticks: 7 } },
    { method: "tick", expected: { started: true } },
    { method: "pause", expected: { paused: true } },
    { method: "resume", expected: {} },
    { method: "restart_loop", expected: { ok: true, action: "restarted", session: "ses_stub_restart" } },
]

interface PortCase {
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
    {
        name: "restart_loop",
        invoke: (port) => port.restartLoop(),
        expected: { ok: true, action: "restarted", session: "ses_loop_restart" },
    },
    { name: "unknown call", invoke: (port) => port.call("missing"), expected: undefined },
]

interface StubPortCall {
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
            restartLoop() {
                calls.push({ method: "restart_loop" })
                return { ok: true, action: "restarted", session: "ses_stub_restart" }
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

    it("serves an opt-in loop session and parent override from the port", () => {
        // Arrange
        const port = createBoardDataPort({ loop: { session: "s-loop", parent: "s-parent", running: true } })

        // Act
        const result = port.loop()

        // Assert
        expect(result).toEqual({
            paused: false,
            ticks: 0,
            session: "s-loop",
            parent: "s-parent",
            running: true,
        })
    })

    it("restarts the deterministic loop with the expected session and refreshes the live session", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const reply = port.restartLoop({ expected_session: "ses_loop" })

        // Assert
        expect(reply).toEqual({
            ok: true,
            action: "restarted",
            session: "ses_loop_restart",
            previous_session: "ses_loop",
        })
        expect(port.loop()).toEqual({
            paused: false,
            ticks: 0,
            session: "ses_loop_restart",
            running: true,
        })
    })

    it("serves a long done task list for wrapped toolbar checks", () => {
        // Arrange
        const port = createBoardDataPort({ long: true })

        // Act
        const tasks = port.call("board_tasks") as { id: string; status: string }[]

        // Assert
        expect(tasks.filter((task) => task.status === "done")).toHaveLength(18)
        expect(tasks.some((task) => task.id === "T-0501")).toBe(true)
    })

    it("counts a long done list in the status query", () => {
        // Arrange
        const port = createBoardDataPort({ long: true })

        // Act
        const status = port.call("status") as { counts: { done: number } }

        // Assert
        expect(status.counts.done).toBe(18)
    })

    it("counts a long done list in the stats query", () => {
        // Arrange
        const port = createBoardDataPort({ long: true })

        // Act
        const stats = port.call("stats") as { total: number; counts: { done: number } }

        // Assert
        expect(stats.total).toBe(24)
        expect(stats.counts.done).toBe(18)
    })

    it("adds an attachment with supplied metadata", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = port.call("attach_file", {
            id: "T-0102",
            file_name: "report.txt",
            media_type: "text/plain",
            content: "aGVsbG8=",
        })

        // Assert
        expect(result).toEqual({
            id: "A-T-0102-added-1",
            task_id: "T-0102",
            original_file_name: "report.txt",
            display_name: "report.txt",
            media_type: "text/plain",
            byte_size: 5,
            sha256: `${"0".repeat(63)}1`,
            created_at: "2026-01-05T00:00:00Z",
            storage_path: "attachments/T-0102/A-T-0102-added-1-report.txt",
        })
    })

    it("falls back to deterministic defaults when attach_file params are missing", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = port.call("attach_file", {})

        // Assert
        expect(result).toEqual({
            id: "A--added-1",
            task_id: "",
            original_file_name: "attachment.bin",
            display_name: "attachment.bin",
            media_type: "application/octet-stream",
            byte_size: 0,
            sha256: `${"0".repeat(63)}1`,
            created_at: "2026-01-05T00:00:00Z",
            storage_path: "attachments//A--added-1-attachment.bin",
        })
    })

    it("shows an added attachment in the task detail", () => {
        // Arrange
        const port = createBoardDataPort()
        port.call("attach_file", {
            id: "T-0102",
            file_name: "report.txt",
            media_type: "text/plain",
            content: "aGVsbG8=",
        })

        // Act
        const result = port.call("show", { id: "T-0102" })

        // Assert
        expect(result).toMatchObject({
            id: "T-0102",
            attachment_count: 3,
            attachments: [
                { id: "A-0102-1" },
                { id: "A-0102-2" },
                { id: "A-T-0102-added-1", display_name: "report.txt" },
            ],
        })
    })

    it("removes an attachment entry", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = port.call("remove_attachment", {
            id: "T-0102",
            attachment_id: "A-0102-2",
        })

        // Assert
        expect(result).toEqual({})
    })

    it("shows remaining attachments after removing one", () => {
        // Arrange
        const port = createBoardDataPort()
        port.call("remove_attachment", { id: "T-0102", attachment_id: "A-0102-2" })

        // Act
        const result = port.call("show", { id: "T-0102" })

        // Assert
        expect(result).toMatchObject({
            id: "T-0102",
            attachment_count: 1,
            attachments: [{ id: "A-0102-1" }],
        })
    })

    it("returns empty bytes when opening an attachment", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = port.call("open_attachment", {
            id: "T-0102",
            attachment_id: "A-0102-1",
        })

        // Assert
        expect(result).toEqual({ content_base64: "" })
    })
})

describe("rich task detail fixture (state-based unit tests)", () => {
    it("serves every rich detail field for the selected task", () => {
        // Arrange
        const port = createRichDetailPort()

        // Act
        const result = port.call("show", { id: "T-0102" }) as {
            title: string
            body: string
            acceptance: string
            checkpoint: string
            touches: string[]
            deps: string[]
            reviews: { verdict: string; model_family: string; summary: string }[]
        }

        // Assert
        expect(result.title).toBe(
            "Backlog beta with a deliberately long title that has to wrap beside the dialog actions",
        )
        expect(result.body).toBe("Rich description first line\nRich description second line")
        expect(result.acceptance).toContain("Acceptance line 29")
        expect(result.touches).toEqual([
            "plugin/gui/view.js",
            "plugin/gui/board-model.js",
            "plugin/test/board-model.test.ts",
        ])
        expect(result.deps).toEqual(["T-0101", "T-0201"])
        expect(result.reviews).toEqual([{ verdict: "APPROVE", model_family: "primary", summary: "Reads well" }])
        const positions = ["2026-01-02T03:04:05Z", "2026-01-02T04:05:06Z", "2026-01-02T05:06:07Z"].map((stamp) =>
            result.checkpoint.indexOf(stamp),
        )
        expect(positions.every((position) => position >= 0)).toBe(true)
        expect(positions).toEqual([...positions].sort((left, right) => left - right))
    })

    it("preserves the base attachment metadata on the rich task", () => {
        // Arrange
        const base = createBoardDataPort()
        const rich = createRichDetailPort()
        const expected = base.call("show", { id: "T-0102" }) as {
            attachments: unknown
            attachment_count: number
        }

        // Act
        const result = rich.call("show", { id: "T-0102" }) as { attachments: unknown; attachment_count: number }

        // Assert
        expect(result.attachments).toEqual(expected.attachments)
        expect(result.attachment_count).toBe(expected.attachment_count)
    })

    it("delegates unrelated methods for the rich task id to the base port", () => {
        // Arrange
        const port = createRichDetailPort()

        // Act
        const result = port.call("open_attachment", { id: "T-0102", attachment_id: "A-0102-1" })

        // Assert
        expect(result).toEqual({ content_base64: "" })
    })

    it("serves another task id from the base board port", () => {
        // Arrange
        const port = createRichDetailPort()

        // Act
        const result = port.call("show", { id: "T-0101" }) as { id: string; title: string; body?: string }

        // Assert
        expect(result.id).toBe("T-0101")
        expect(result.title).toBe("Backlog alpha")
        expect(result.body).toBeUndefined()
    })

    it("serves the base board fallback task when show has no id", () => {
        // Arrange
        const port = createRichDetailPort()

        // Act
        const result = port.call("show") as { id: string; body?: string }

        // Assert
        expect(result.id).toBe("T-0101")
        expect(result.body).toBeUndefined()
    })
})

describe("mutable workflow board fixture (state-based unit tests)", () => {
    it("serves the deterministic initial board and isolates task data between ports", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const snapshot = port.snapshot()

        // Assert
        expect(snapshot.tasks.map((task) => task.id)).toEqual([
            "T-0101",
            "T-0102",
            "T-0103",
            "T-0201",
            "T-0202",
            "T-0203",
        ])
        expect(snapshot.tasks[1]).toMatchObject({
            id: "T-0102",
            title: "Backlog beta",
            acceptance: "Acceptance: verify isolated fixture workflow",
            body: "Workflow fixture task body",
        })
        expect(snapshot.status.counts).toMatchObject({ backlog: 3, ready: 3, doing: 0 })
        expect(snapshot.status.paused).toBe(false)
        expect(snapshot.loop).toEqual({ paused: false, ticks: 0 })
        expect(snapshot.loopState).toMatchObject({ ticks: 0, paused: false })
        expect(snapshot.stats.total).toBe(6)
        expect(snapshot.controls).toEqual({
            ticks: 0,
            paused: false,
            tickCalls: 0,
            pauseCalls: 0,
            resumeCalls: 0,
        })
        expect(snapshot.calls).toEqual([])
    })

    it.each([
        {
            name: "ensure",
            method: "ensure",
            params: undefined,
            select: (result: unknown) => result,
            expected: {
                ok: true,
                root: "/repo",
                initialized: true,
                version: "1.0.0",
                protocol: 4,
                restarted: false,
            },
        },
        {
            name: "list",
            method: "list",
            params: { limit: 2 },
            select: (result: unknown) => (result as { id: string }[]).length,
            expected: 6,
        },
        {
            name: "board_tasks",
            method: "board_tasks",
            params: undefined,
            select: (result: unknown) => (result as { id: string }[])[0].id,
            expected: "T-0101",
        },
        {
            name: "status",
            method: "status",
            params: undefined,
            select: (result: unknown) => (result as { counts: { backlog: number } }).counts.backlog,
            expected: 3,
        },
        {
            name: "show by id",
            method: "show",
            params: { id: "T-0102" },
            select: (result: unknown) => (result as { id: string }).id,
            expected: "T-0102",
        },
        {
            name: "show fallback",
            method: "show",
            params: undefined,
            select: (result: unknown) => (result as { id: string }).id,
            expected: "T-0101",
        },
        {
            name: "loop_status",
            method: "loop_status",
            params: undefined,
            select: (result: unknown) => (result as { ticks: number }).ticks,
            expected: 0,
        },
        {
            name: "stats",
            method: "stats",
            params: undefined,
            select: (result: unknown) => (result as { total: number }).total,
            expected: 6,
        },
        {
            name: "quota",
            method: "quota",
            params: undefined,
            select: (result: unknown) => (result as { degraded: boolean }).degraded,
            expected: false,
        },
        {
            name: "sync_status",
            method: "sync_status",
            params: undefined,
            select: (result: unknown) => (result as { link_count: number }).link_count,
            expected: 0,
        },
        {
            name: "rules",
            method: "rules",
            params: undefined,
            select: (result: unknown) =>
                (result as { count: number; rules: { id: string; title: string }[] }).rules.map(
                    (rule) => `${rule.id}:${rule.title}`,
                ),
            expected: ["R-0001:Workflow fixture rule"],
        },
        {
            name: "model_selections",
            method: "model_selections",
            params: undefined,
            select: (result: unknown) =>
                (result as { roles: Array<{ role: string }>; needs_recovery: boolean }).roles.length,
            expected: 10,
        },
        {
            name: "unknown",
            method: "missing",
            params: { value: 1 },
            select: (result: unknown) => result,
            expected: undefined,
        },
    ])("serves the $name query from workflow fixture state", ({ method, params, select, expected }) => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call(method, params)

        // Assert
        expect(select(result)).toEqual(expected)
        expect(port.snapshot().calls).toEqual([params === undefined ? { method } : { method, params }])
    })

    it("keeps unchanged read models referentially stable across queries", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const firstTasks = port.call("list")
        const secondTasks = port.call("board_tasks")
        const firstStatus = port.call("status")
        const secondStatus = port.call("status")

        // Assert
        expect(secondTasks).toBe(firstTasks)
        expect(secondStatus).toBe(firstStatus)
    })

    it("isolates snapshots from caller mutation", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        const snapshot = port.snapshot()

        // Act
        snapshot.tasks[0].title = "mutated by caller"

        // Assert
        expect(port.snapshot().tasks[0].title).toBe("Backlog alpha")
    })

    it("replaces cached read models after a task mutation", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        const beforeTasks = port.call("list")
        const beforeStatus = port.call("status") as { counts: { backlog: number; doing: number } }

        // Act
        port.call("claim", { id: "T-0102", owner: "worker-one" })
        const afterTasks = port.call("list")
        const afterStatus = port.call("status") as { counts: { backlog: number; doing: number } }

        // Assert
        expect(afterTasks).not.toBe(beforeTasks)
        expect(afterStatus).not.toBe(beforeStatus)
        expect(afterStatus.counts).toMatchObject({ backlog: 2, doing: 1 })
        expect(beforeStatus.counts).toMatchObject({ backlog: 3, doing: 0 })
    })

    it("replaces cached control read models after a control mutation", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        const beforeStatus = port.call("status")
        const beforeLoop = port.call("loop_status") as { ticks: number }

        // Act
        port.tick()
        const afterStatus = port.call("status")
        const afterLoop = port.call("loop_status") as { ticks: number }

        // Assert
        expect(afterStatus).not.toBe(beforeStatus)
        expect(afterLoop).not.toBe(beforeLoop)
        expect(afterLoop.ticks).toBe(1)
    })

    it("adds a backlog task when acceptance criteria are absent", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const created = port.call("add", { title: "New backlog task", ready: false })

        // Assert
        expect(created).toEqual({ id: "T-0301", status: "backlog" })
        expect(port.snapshot().tasks.find((task) => task.id === "T-0301")).toMatchObject({
            title: "New backlog task",
            status: "backlog",
            acceptance: undefined,
        })
        expect(port.snapshot().status.counts).toMatchObject({ backlog: 4, ready: 3 })
    })

    it("adds a ready task with acceptance criteria", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const created = port.call("add", {
            title: "New ready task",
            acceptance: "Criteria text",
            ready: true,
        })

        // Assert
        expect(created).toEqual({ id: "T-0301", status: "ready" })
        expect(port.snapshot().tasks.find((task) => task.id === "T-0301")).toMatchObject({
            title: "New ready task",
            status: "ready",
            acceptance: "Criteria text",
        })
        expect(port.snapshot().status.counts).toMatchObject({ backlog: 3, ready: 4 })
    })

    it("creates a task with empty defaults when add parameters are omitted", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const created = port.call("add")

        // Assert
        expect(created).toEqual({ id: "T-0301", status: "backlog" })
        expect(port.snapshot().tasks.find((task) => task.id === "T-0301")?.title).toBe("")
    })

    it("claims a backlog task into doing with the requested owner", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const claimed = port.call("claim", { id: "T-0102", owner: "worker-one" })

        // Assert
        expect(claimed).toMatchObject({
            id: "T-0102",
            status: "doing",
            owner: "worker-one",
            owner_session: "worker-one",
        })
        const snapshot = port.snapshot()
        expect(snapshot.tasks.find((task) => task.id === "T-0102")).toMatchObject({
            status: "doing",
            owner: "worker-one",
        })
        expect(snapshot.status.counts).toMatchObject({ backlog: 2, doing: 1 })
        expect(snapshot.status.wip).toMatchObject({ doing: 1, load: 1 })
    })

    it.each([
        {
            name: "an ownerless task",
            params: { id: "T-0101" },
            select: (result: unknown): unknown => (result as { owner: string }).owner,
            expected: "",
        },
        {
            name: "an unknown task id",
            params: { id: "missing", owner: "worker" },
            select: (): unknown => "returned",
            expected: undefined,
        },
        {
            name: "a missing task id",
            params: { owner: "worker" },
            select: (): unknown => "returned",
            expected: undefined,
        },
        {
            name: "omitted parameters",
            params: undefined,
            select: (): unknown => "returned",
            expected: undefined,
        },
    ])("returns the expected claim result for $name", ({ params, select, expected }) => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const claimed = port.call("claim", params)

        // Assert
        expect(expected === undefined ? claimed : select(claimed)).toEqual(expected)
    })

    it("advances tick state through the control port", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const tick = port.tick()

        // Assert
        expect(tick).toEqual({ started: true })
        expect(port.snapshot().controls).toMatchObject({ ticks: 1, tickCalls: 1 })
        expect(port.snapshot().loop).toEqual({ paused: false, ticks: 1 })
    })

    it("reports the initial loop state through the control port", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const loop = port.loop()

        // Assert
        expect(loop).toEqual({ paused: false, ticks: 0 })
    })

    it("restarts the workflow loop session with an expected session", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const reply = port.restartLoop({ expected_session: "ses_child" })

        // Assert
        expect(reply).toEqual({
            ok: true,
            action: "restarted",
            session: "ses_loop_restart",
            previous_session: "ses_child",
        })
        expect(port.loop()).toEqual({ paused: false, ticks: 0, session: "ses_loop_restart", running: true })
        expect(port.snapshot().loop).toEqual({
            paused: false,
            ticks: 0,
            session: "ses_loop_restart",
            running: true,
        })
        expect(port.snapshot().loopState.paused).toBe(false)
    })

    it("restarts the workflow loop session without an expected session", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const reply = port.restartLoop()

        // Assert
        expect(reply).toEqual({ ok: true, action: "restarted", session: "ses_loop_restart" })
        expect(port.loop()).toEqual({ paused: false, ticks: 0, session: "ses_loop_restart", running: true })
        expect(port.snapshot().loop).toEqual({
            paused: false,
            ticks: 0,
            session: "ses_loop_restart",
            running: true,
        })
        expect(port.snapshot().loopState.paused).toBe(false)
    })

    it("pauses the workflow board state", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const paused = port.pause()

        // Assert
        expect(paused).toEqual({ paused: true })
        expect(port.snapshot().status).toMatchObject({
            paused: true,
            paused_reason: "paused by workflow fixture",
        })
        expect(port.snapshot().loop.paused).toBe(true)
        expect(port.snapshot().controls).toMatchObject({ paused: true, pauseCalls: 1 })
    })

    it("resumes the workflow board state", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        port.pause()

        // Act
        const resumed = port.resume()

        // Assert
        expect(resumed).toEqual({})
        expect(port.snapshot().status.paused).toBe(false)
        expect(port.snapshot().loop.paused).toBe(false)
        expect(port.snapshot().controls).toMatchObject({ paused: false, resumeCalls: 1 })
    })

    it("reports an initialized board and notifies an observer after each port operation", () => {
        // Arrange
        const snapshots: WorkflowBoardSnapshot[] = []
        const port = createWorkflowBoardPort((snapshot) => snapshots.push(snapshot))

        // Act
        const initialized = port.ensure()

        // Assert
        expect(initialized).toEqual({ initialized: true })
        expect(snapshots).toHaveLength(1)
        expect(snapshots[0].tasks).toHaveLength(6)
        expect(snapshots[0].controls.ticks).toBe(0)
    })
})

describe("model selection fixture state (state-based unit tests)", () => {
    it("answers model selection reads on the deterministic port", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const initial = port.call("model_selections") as {
            needs_recovery: boolean
            roles: Array<{ role: string; model: string | null }>
        }

        // Assert
        expect(initial.needs_recovery).toBe(true)
        expect(initial.roles.find((role) => role.role === "worker")?.model).toBe("p/a-model")
    })

    it("applies model and effort writes on the deterministic port", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const updated = port.call("set_model_selections", {
            models: { worker: "p/c-model" },
            efforts: { primary: "high" },
        }) as { roles: Array<{ role: string; model: string | null; effort: string | null }> }

        // Assert
        expect(updated.roles.find((role) => role.role === "worker")?.model).toBe("p/c-model")
        expect(updated.roles.find((role) => role.role === "primary")?.effort).toBe("high")
    })

    it("recovers the Fleet loop on the deterministic port", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const recovered = port.call("model_recover")

        // Assert
        expect(recovered).toEqual({
            ok: true,
            action: "retargeted",
            next_step: "The live loop session now uses the configured model.",
        })
    })

    it("restarts the Fleet loop on the deterministic port", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const restarted = port.call("loop_restart")

        // Assert
        expect(restarted).toEqual({
            ok: true,
            action: "restarted",
            session: "ses_loop",
            next_step: "Run fleet_tick if you want a fresh loop to start ticking.",
        })
    })

    it("reports an unreadable override file when unreadableOverride is set", () => {
        // Arrange
        const port = createBoardDataPort({ unreadableOverride: true })

        // Act
        const view = port.call("model_selections") as {
            conflicts: Array<{ role?: string; model?: string; source_path?: string; error?: string }>
        }

        // Assert
        expect(view.conflicts).toEqual([
            { role: "architect", model: "p/x-model", source_path: "global/opencode.jsonc" },
            { source_path: "global/opencode-unreadable.jsonc", error: "permission denied" },
        ])
    })

    it("exposes the initial model selections and recovery state in the workflow snapshot", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const snapshot = port.snapshot()

        // Assert
        expect(snapshot.modelSelections.needs_recovery).toBe(true)
        expect(snapshot.modelSelections.recovery_hint).toContain("p/old-model")
        expect(snapshot.modelSelections.effort_levels).toEqual(["low", "medium", "high"])
        expect(snapshot.modelSelections.conflicts).toEqual([
            { role: "architect", model: "p/x-model", source_path: "global/opencode.jsonc" },
        ])
        expect(snapshot.modelSelections.roles.find((role) => role.role === "architect")).toMatchObject({
            model: "p/b-model",
            effort: "high",
            conflicts: [{ role: "architect", model: "p/x-model", source_path: "global/opencode.jsonc" }],
        })
    })

    it("journals and applies valid model and effort updates atomically", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("set_model_selections", {
            models: { worker: "p/c-model" },
            efforts: { primary: "high" },
        }) as { roles: Array<{ role: string; model: string | null; effort: string | null }> }

        // Assert
        expect(result.roles.find((role) => role.role === "worker")?.model).toBe("p/c-model")
        expect(result.roles.find((role) => role.role === "primary")?.effort).toBe("high")
        expect(port.snapshot().modelSelections.roles.find((role) => role.role === "worker")?.model).toBe("p/c-model")
        expect(port.snapshot().calls).toEqual([
            {
                method: "set_model_selections",
                params: { models: { worker: "p/c-model" }, efforts: { primary: "high" } },
            },
        ])
    })

    it("accepts a models-only update and leaves efforts untouched", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("set_model_selections", { models: { primary: "p/a-model" } }) as {
            roles: Array<{ role: string; model: string | null; effort: string | null }>
        }

        // Assert
        expect(result.roles.find((role) => role.role === "primary")).toMatchObject({
            model: "p/a-model",
            effort: "medium",
        })
    })

    it("accepts an efforts-only update and leaves models untouched", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("set_model_selections", { efforts: { architect: "low" } }) as {
            roles: Array<{ role: string; model: string | null; effort: string | null }>
        }

        // Assert
        expect(result.roles.find((role) => role.role === "architect")).toMatchObject({
            model: "p/b-model",
            effort: "low",
        })
    })

    it("accepts a model reference with a variant when the base model is in the catalog", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("set_model_selections", { models: { primary: "p/a-model#high" } }) as {
            roles: Array<{ role: string; model: string | null; effort: string | null }>
        }

        // Assert
        expect(result.roles.find((role) => role.role === "primary")).toMatchObject({
            model: "p/a-model#high",
            effort: "medium",
        })
    })

    it("rejects an empty selection update like the engine and journals nothing", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        let error: unknown
        try {
            port.call("set_model_selections")
        } catch (caught) {
            error = caught
        }

        // Assert
        expect((error as Error).message).toBe("invalid model selection: request names no model or effort to change")
        expect(port.snapshot().calls).toEqual([{ method: "set_model_selections" }])
    })

    it("journals loop recovery, reports ok/action/next_step, and clears the recovery state", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("model_recover")

        // Assert
        expect(result).toEqual({
            ok: true,
            action: "retargeted",
            next_step: "The live loop session now uses the configured model.",
        })
        expect(port.snapshot().modelSelections.needs_recovery).toBe(false)
        expect(port.snapshot().modelSelections.recovery_hint).toBeNull()
        expect(port.snapshot().calls).toEqual([{ method: "model_recover" }])
    })

    it("journals a loop restart request and reports ok/action/next_step", () => {
        // Arrange
        const port = createWorkflowBoardPort()

        // Act
        const result = port.call("loop_restart")

        // Assert
        expect(result).toEqual({
            ok: true,
            action: "restarted",
            session: "ses_loop",
            next_step: "Run fleet_tick if you want a fresh loop to start ticking.",
        })
        expect(port.snapshot().calls).toEqual([{ method: "loop_restart" }])
    })

    it("reports a forced recovery failure with ok false and leaves selection state unchanged", () => {
        // Arrange
        const port = createWorkflowBoardPort(undefined, { failModelRecover: true })
        const before = port.snapshot().modelSelections

        // Act
        const result = port.call("model_recover")

        // Assert
        expect(result).toEqual({
            ok: false,
            action: "busy",
            error: "a Fleet loop operation is already in progress for this project",
            next_step:
                "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_model_recover.",
        })
        expect(port.snapshot().modelSelections).toEqual(before)
        expect(port.snapshot().calls).toEqual([{ method: "model_recover" }])
    })

    it("reports a forced restart failure with ok false and journals the request", () => {
        // Arrange
        const port = createWorkflowBoardPort(undefined, { failLoopRestart: true })

        // Act
        const result = port.call("loop_restart")

        // Assert
        expect(result).toEqual({
            ok: false,
            action: "busy",
            error: "a Fleet loop operation is already in progress for this project",
            next_step:
                "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_loop_restart.",
        })
        expect(port.snapshot().calls).toEqual([{ method: "loop_restart" }])
    })

    it.each([
        { name: "a non-object models payload", params: { models: "worker" }, message: "models must be an object" },
        { name: "an array models payload", params: { models: [] }, message: "models must be an object" },
        { name: "a non-object efforts payload", params: { efforts: [] }, message: "efforts must be an object" },
        {
            name: "an unknown model role",
            params: { models: { ghost: "p/a-model" } },
            message: "invalid model selection: ghost is not a selectable role",
        },
        {
            name: "a non-string model",
            params: { models: { worker: 42 } },
            message: "invalid model selection: worker model must be a provider/model reference",
        },
        {
            name: "an empty model",
            params: { models: { worker: "" } },
            message: "invalid model selection: worker model must not be empty or contain whitespace",
        },
        {
            name: "a model with whitespace",
            params: { models: { worker: "p/a model" } },
            message: "invalid model selection: worker model must not be empty or contain whitespace",
        },
        {
            name: "a model with an empty variant",
            params: { models: { worker: "p/a-model#" } },
            message: "invalid model selection: worker model has an empty variant; use provider/model#variant",
        },
        {
            name: "a malformed model",
            params: { models: { worker: "invalid" } },
            message: "invalid model selection: worker model must be a provider/model reference",
        },
        {
            name: "a model outside the catalog",
            params: { models: { worker: "p/missing-model" } },
            message: "invalid model selection: worker model p/missing-model is not in the model catalog",
        },
        {
            name: "an unknown effort role",
            params: { efforts: { ghost: "low" } },
            message: "invalid model selection: ghost does not support an effort selection",
        },
        {
            name: "an effort for a role without effort levels",
            params: { efforts: { worker: "low" } },
            message: "invalid model selection: worker does not support an effort selection",
        },
        {
            name: "a non-string effort",
            params: { efforts: { primary: 5 } },
            message: "invalid model selection: primary effort 5 is not one of low, medium, high",
        },
        {
            name: "an unsupported effort level",
            params: { efforts: { primary: "extreme" } },
            message: "invalid model selection: primary effort extreme is not one of low, medium, high",
        },
        {
            name: "the empty effort clear value",
            params: { efforts: { primary: "" } },
            message: "invalid model selection: primary effort  is not one of low, medium, high",
        },
    ])("rejects $name without changing selection state", ({ params, message }) => {
        // Arrange
        const port = createWorkflowBoardPort()
        const before = port.snapshot().modelSelections

        // Act
        let error: unknown
        try {
            port.call("set_model_selections", params)
        } catch (caught) {
            error = caught
        }

        // Assert
        expect(error).toBeInstanceOf(Error)
        expect((error as Error).message).toBe(message)
        expect(port.snapshot().modelSelections).toEqual(before)
    })

    it("does not apply model updates when a later effort update is rejected", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        const before = port.snapshot().modelSelections

        // Act
        let error: unknown
        try {
            port.call("set_model_selections", { models: { worker: "p/c-model" }, efforts: { worker: "low" } })
        } catch (caught) {
            error = caught
        }

        // Assert
        expect((error as Error).message).toBe("invalid model selection: worker does not support an effort selection")
        expect(port.snapshot().modelSelections).toEqual(before)
    })

    it("collects every validation problem in the engine's order and prefix", () => {
        // Arrange
        const port = createWorkflowBoardPort()
        const before = port.snapshot().modelSelections

        // Act
        let error: unknown
        try {
            port.call("set_model_selections", {
                models: { worker: "p/missing-model" },
                efforts: { primary: "" },
            })
        } catch (caught) {
            error = caught
        }

        // Assert
        expect((error as Error).message).toBe(
            "invalid model selection: worker model p/missing-model is not in the model catalog; primary effort  is not one of low, medium, high",
        )
        expect(port.snapshot().modelSelections).toEqual(before)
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
        expect({ status: response.status, body: (await response.json()) as unknown }).toEqual({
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
            expect({ status: response.status, body: (await response.json()) as unknown }).toEqual({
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
        expect({ status: response.status, body: (await response.json()) as unknown }).toEqual({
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
        expect({ status: response.status, body: (await response.json()) as unknown }).toEqual({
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

    it("returns the port error reason when a call throws", async () => {
        // Arrange
        const { port, calls } = createStubBoardPort()
        const failing: BoardDataPort = {
            ...port,
            call(method, params) {
                if (method === "set_model_selections") throw new Error("worker: model invalid")
                return port.call(method, params)
            },
        }
        const fetch = createBoardFetch(failing)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
            method: "POST",
            body: JSON.stringify({ input: { method: "set_model_selections", params: { models: { worker: "x" } } } }),
        })

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 500,
            body: { error: { message: "worker: model invalid" }, message: "worker: model invalid" },
        })
        expect(calls).toEqual([])
    })

    it("returns a non-Error port rejection as a string reason", async () => {
        // Arrange
        const { port } = createStubBoardPort()
        const failing: BoardDataPort = {
            ...port,
            call() {
                throw "plain rejection"
            },
        }
        const fetch = createBoardFetch(failing)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
            method: "POST",
            body: JSON.stringify({ input: { method: "list" } }),
        })

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 500,
            body: { error: { message: "plain rejection" }, message: "plain rejection" },
        })
    })
})

interface TempPackageFixture {
    root: string
    cleanup: () => void
}

function createTempPackageFixture(): TempPackageFixture {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-gui-package-"))
    return {
        root,
        cleanup: () => {
            rmSync(root, { recursive: true, force: true })
        },
    }
}

function createRenamedEntryGuiPackage(): TempPackageFixture {
    const fixture = createTempPackageFixture()
    const guiDir = join(fixture.root, "gui")
    cpSync(join(process.cwd(), "gui"), guiDir, { recursive: true })
    rmSync(join(guiDir, "plugin.toml"))
    rmSync(join(guiDir, "init.js"))
    cpSync(join(process.cwd(), "gui/init.js"), join(guiDir, "base-entry.js"))
    writeFileSync(
        join(guiDir, "renamed-entry.js"),
        [
            'const plugin = require("@opencode/plugin")',
            'const base = require("./base-entry")',
            "module.exports = plugin.defineWindow((ctx) => {",
            "    base.setup(ctx)",
            "    ctx.AddCommand({",
            '        id: "custom-entry-marker",',
            '        title: "Custom entry",',
            "        run() {},",
            "    })",
            "})",
            "",
        ].join("\n"),
    )
    writeFileSync(
        join(guiDir, "plugin.toml"),
        [
            "# Fixture manifest with a differently named entry",
            'id = "oc-fleet-fixture"',
            'name = "Fleet Fixture"',
            'version = "0.0.0"',
            'contract = "1.21"',
            'description = "Fixture package with a differently named entry"',
            'entry = "renamed-entry.js"',
            'capabilities = ["server-write"]',
            "",
        ].join("\n"),
    )
    writeFileSync(
        join(fixture.root, "package.json"),
        JSON.stringify({
            name: "oc-fleet-fixture-gui",
            version: "0.0.0",
            exports: { "./gui-experimental": "./gui/plugin.toml" },
        }),
    )
    return fixture
}

function createContractGuiPackage(contract: string): TempPackageFixture {
    const fixture = createTempPackageFixture()
    const guiDir = join(fixture.root, "gui")
    cpSync(join(process.cwd(), "gui"), guiDir, { recursive: true })
    rmSync(join(guiDir, "plugin.toml"))
    writeFileSync(
        join(guiDir, "contract-entry.js"),
        [
            'const plugin = require("@opencode/plugin")',
            'const base = require("./init.js")',
            "module.exports = plugin.defineWindow((ctx) => {",
            `    if (plugin.contract !== ${JSON.stringify(contract)}) throw new Error("unexpected contract " + String(plugin.contract))`,
            "    base.setup(ctx)",
            "    ctx.AddCommand({",
            '        id: "contract-marker",',
            '        title: "Contract marker",',
            "        run() {},",
            "    })",
            "})",
            "",
        ].join("\n"),
    )
    writeFileSync(
        join(guiDir, "plugin.toml"),
        [
            'id = "oc-fleet-fixture"',
            'name = "Fleet Fixture"',
            'version = "0.0.0"',
            `contract = ${JSON.stringify(contract)}`,
            'entry = "contract-entry.js"',
            'capabilities = ["server-write"]',
            "",
        ].join("\n"),
    )
    writeFileSync(
        join(fixture.root, "package.json"),
        JSON.stringify({
            name: "oc-fleet-fixture-contract-gui",
            version: "0.0.0",
            exports: { "./gui-experimental": "./gui/plugin.toml" },
        }),
    )
    return fixture
}

function createManifestGuiPackage(packageName: string, manifest: string): TempPackageFixture {
    const fixture = createTempPackageFixture()
    const guiDir = join(fixture.root, "gui")
    mkdirSync(guiDir)
    writeFileSync(join(guiDir, "plugin.toml"), manifest)
    writeFileSync(join(guiDir, "init.js"), "module.exports = {}\n")
    writeFileSync(
        join(fixture.root, "package.json"),
        JSON.stringify({
            name: packageName,
            version: "0.0.0",
            exports: { "./gui-experimental": "./gui/plugin.toml" },
        }),
    )
    return fixture
}

describe("Desktop GUI plugin host server", () => {
    let server: PluginHostServer

    beforeAll(async () => {
        server = await startPluginHostServer()
    })

    afterAll(async () => {
        await server.close()
    })

    it("serves the fixture page", async () => {
        // Arrange
        const pageUrl = `${server.url}/`

        // Act
        const page = await fetch(pageUrl)

        // Assert
        expect(page.status).toBe(200)
        expect(await page.text()).toContain("/fixture/plugin-host.js")
    })

    // Contract: the harness exposes the package-resolved manifest entry at a
    // stable URL and fails closed for invalid package exports or entries.
    it("serves the resolved package entry at the stable harness URL", async () => {
        // Arrange
        const moduleUrl = `${server.url}/plugin/entry.js`

        // Act
        const entry = await fetch(moduleUrl)

        // Assert
        expect(entry.status).toBe(200)
        expect(await entry.text()).toContain("createPsychoscriptHost")
    })

    it("exposes the resolved package modules and entry URL through the harness manifest", async () => {
        // Arrange
        const fixture = createRenamedEntryGuiPackage()
        const custom = await startPluginHostServer({ packageRoot: fixture.root })
        let status: number | undefined
        let metadata: unknown
        try {
            // Act
            const response = await fetch(`${custom.url}/plugin/modules.json`)
            status = response.status
            metadata = await response.json()
        } finally {
            await custom.close()
            fixture.cleanup()
        }

        // Assert
        expect(status).toBe(200)
        const parsed = metadata as {
            entry: { name: string; url: string }
            modules: { name: string; url: string }[]
        }
        const moduleUrls = new Map(parsed.modules.map((module) => [module.name, module.url]))
        expect(parsed.entry).toEqual({ name: "renamed-entry.js", url: "/plugin/entry.js" })
        expect(moduleUrls.get("renamed-entry.js")).toBe("/plugin/entry.js")
        expect(moduleUrls.get("base-entry.js")).toBe("/plugin/base-entry.js")
        expect(moduleUrls.get("bridge.js")).toBe("/plugin/bridge.js")
    })

    it("serves a differently named manifest entry through the stable harness URL", async () => {
        // Arrange
        const fixture = createRenamedEntryGuiPackage()
        const custom = await startPluginHostServer({ packageRoot: fixture.root })
        let status: number | undefined
        let source: string | undefined
        try {
            // Act
            const response = await fetch(`${custom.url}/plugin/entry.js`)
            status = response.status
            source = await response.text()
        } finally {
            await custom.close()
            fixture.cleanup()
        }

        // Assert
        expect(status).toBe(200)
        expect(source).toContain("custom-entry-marker")
        expect(source).toContain('require("./base-entry")')
    })

    it("fails closed when the package has no name", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        writeFileSync(join(fixture.root, "package.json"), JSON.stringify({ version: "0.0.0", exports: {} }))
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has no package name")
    })

    it("fails closed when the package does not export the GUI manifest", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-no-export",
                version: "0.0.0",
                exports: { ".": "./index.js" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("does not export ./gui-experimental")
    })

    it("fails closed when the GUI export is not a TOML manifest", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        writeFileSync(join(fixture.root, "index.js"), "")
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-bad-export",
                version: "0.0.0",
                exports: { "./gui-experimental": "./index.js" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("must resolve to a plugin.toml manifest")
    })

    it("fails closed when the GUI manifest declares no entry", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        mkdirSync(join(fixture.root, "gui"))
        writeFileSync(join(fixture.root, "gui/plugin.toml"), 'id = "oc-fleet-fixture"\nname = "Fleet Fixture"\n')
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-no-entry",
                version: "0.0.0",
                exports: { "./gui-experimental": "./gui/plugin.toml" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has no entry")
    })

    it("fails closed when the GUI manifest entry escapes the GUI folder", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        mkdirSync(join(fixture.root, "gui"))
        writeFileSync(join(fixture.root, "gui/plugin.toml"), 'entry = "../outside.js"\n')
        writeFileSync(join(fixture.root, "outside.js"), "")
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-invalid-entry",
                version: "0.0.0",
                exports: { "./gui-experimental": "./gui/plugin.toml" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid entry")
    })

    it("fails closed when the GUI manifest entry is empty", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        mkdirSync(join(fixture.root, "gui"))
        writeFileSync(join(fixture.root, "gui/plugin.toml"), 'entry = ""\n')
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-empty-entry",
                version: "0.0.0",
                exports: { "./gui-experimental": "./gui/plugin.toml" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid entry")
    })

    it("fails closed when the manifest entry file is missing", async () => {
        // Arrange
        const fixture = createTempPackageFixture()
        mkdirSync(join(fixture.root, "gui"))
        writeFileSync(join(fixture.root, "gui/plugin.toml"), 'entry = "missing.js"\n')
        writeFileSync(
            join(fixture.root, "package.json"),
            JSON.stringify({
                name: "oc-fleet-fixture-missing-entry",
                version: "0.0.0",
                exports: { "./gui-experimental": "./gui/plugin.toml" },
            }),
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("entry missing.js is missing")
    })

    it("fails closed when the GUI manifest repeats a top-level key", async () => {
        // Arrange
        const fixture = createManifestGuiPackage(
            "oc-fleet-fixture-duplicate-entry",
            'id = "oc-fleet-fixture"\nentry = "init.js"\nentry = "init.js"\n',
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has a duplicate key entry")
    })

    it("fails closed when the GUI manifest contains an invalid TOML line", async () => {
        // Arrange
        const fixture = createManifestGuiPackage(
            "oc-fleet-fixture-invalid-line",
            'entry = "init.js"\nnot a TOML assignment\n',
        )
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid line")
    })

    it("fails closed when the GUI manifest contains an invalid TOML value", async () => {
        // Arrange
        const fixture = createManifestGuiPackage("oc-fleet-fixture-invalid-value", "entry = init.js\n")
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid value for entry")
    })

    it("fails closed when the GUI manifest entry is not a string", async () => {
        // Arrange
        const fixture = createManifestGuiPackage("oc-fleet-fixture-non-string-entry", "entry = 42\n")
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid entry 42")
    })

    it.each([
        { name: "a missing contract", manifest: 'entry = "init.js"\n' },
        { name: "a non-string contract", manifest: 'entry = "init.js"\ncontract = 42\n' },
        { name: "an empty contract", manifest: 'entry = "init.js"\ncontract = ""\n' },
    ])("fails closed when the GUI manifest has $name", async ({ manifest }) => {
        // Arrange
        const fixture = createManifestGuiPackage("oc-fleet-fixture-contract", manifest)
        let started: PluginHostServer | undefined
        let failure: unknown
        try {
            // Act
            started = await startPluginHostServer({ packageRoot: fixture.root })
        } catch (error) {
            failure = error
        } finally {
            if (started) await started.close()
            fixture.cleanup()
        }

        // Assert
        expect(String(failure)).toContain("has an invalid contract")
    })

    it("serves the fixture host script as JavaScript", async () => {
        // Arrange
        const fixtureUrl = `${server.url}/fixture/plugin-host.js`

        // Act
        const response = await fetch(fixtureUrl)

        // Assert
        expect(response.status).toBe(200)
        expect(response.headers.get("content-type")).toBe("text/javascript; charset=utf-8")
        expect((await response.text()).length).toBeGreaterThan(0)
    })

    it("reports a fixture host composition failure when the fixture script is missing", async () => {
        // Arrange
        const custom = await startPluginHostServer({
            fixtureDir: join(process.cwd(), "test/e2e/fixtures/missing-fixture-dir"),
        })
        let status: number | undefined
        let body: string
        try {
            // Act
            const response = await fetch(`${custom.url}/fixture/plugin-host.js`)
            status = response.status
            body = await response.text()
        } finally {
            await custom.close()
        }

        // Assert
        expect(status).toBe(500)
        expect(body).toContain("fixture host failed:")
    })

    it("serves deterministic board RPC responses", async () => {
        // Arrange
        const rpcUrl = `${server.url}/api/rpc/oc-fleet/call`

        // Act
        const rpc = await fetch(rpcUrl, {
            method: "POST",
            body: JSON.stringify({ input: { method: "board_tasks" } }),
        })

        // Assert
        const body = (await rpc.json()) as { output: { result: { id: string }[] } }
        expect(rpc.status).toBe(200)
        expect(body.output.result[0]).toMatchObject({ id: "T-0101", title: "Backlog alpha" })
    })

    it("records each board RPC with its routed directory", async () => {
        // Arrange
        server.clearRpcCalls()
        const rpcUrl = `${server.url}/api/rpc/oc-fleet/call?location%5Bdirectory%5D=%2Fworkspace-routed`

        // Act
        const rpc = await fetch(rpcUrl, {
            method: "POST",
            body: JSON.stringify({ input: { method: "board_tasks" } }),
        })

        // Assert
        expect(rpc.status).toBe(200)
        expect(server.rpcCalls()).toEqual([{ method: "call", inner: "board_tasks", directory: "/workspace-routed" }])
    })

    it("clears recorded board RPC calls", async () => {
        // Arrange
        await fetch(`${server.url}/api/rpc/oc-fleet/call`, {
            method: "POST",
            body: JSON.stringify({ input: { method: "board_tasks" } }),
        })

        // Act
        server.clearRpcCalls()

        // Assert
        expect(server.rpcCalls()).toEqual([])
    })

    it("rejects an invalid plugin path", async () => {
        // Arrange
        const traversalUrl = `${server.url}/plugin/..%2Fsecret.js`

        // Act
        const traversal = await fetch(traversalUrl)

        // Assert
        expect(traversal.status).toBe(404)
    })

    it("routes a successful non-call RPC method through the board port", async () => {
        // Arrange
        server.clearRpcCalls()

        // Act
        const response = await fetch(`${server.url}/api/rpc/oc-fleet/ensure`, {
            method: "POST",
            body: "{}",
        })

        // Assert
        expect(response.status).toBe(200)
        expect(await response.json()).toEqual({ output: { initialized: true } })
        expect(server.rpcCalls()).toEqual([{ method: "ensure", inner: "ensure", directory: "" }])
    })

    it("serves a missing plugin module as not found", async () => {
        // Arrange
        const missingUrl = `${server.url}/plugin/missing.js`

        // Act
        const missing = await fetch(missingUrl)

        // Assert
        expect(missing.status).toBe(404)
    })

    it("rejects a plugin path containing parent-directory segments", async () => {
        // Arrange
        const dotdotUrl = `${server.url}/plugin/a..b.js`

        // Act
        const response = await fetch(dotdotUrl)

        // Assert
        expect(response.status).toBe(404)
    })

    it("rejects a non-GET plugin module request", async () => {
        // Arrange
        const pluginUrl = `${server.url}/plugin/init.js`

        // Act
        const response = await fetch(pluginUrl, { method: "POST" })

        // Assert
        expect(response.status).toBe(404)
    })

    it("serves an unrecognized POST route as not found", async () => {
        // Arrange
        const routeUrl = `${server.url}/unrecognized`

        // Act
        const response = await fetch(routeUrl, { method: "POST", body: "{}" })

        // Assert
        expect(response.status).toBe(404)
    })

    it("rejects a malformed RPC body", async () => {
        // Arrange
        const rpcUrl = `${server.url}/api/rpc/oc-fleet/call`

        // Act
        const invalidJson = await fetch(rpcUrl, { method: "POST", body: "{" })

        // Assert
        expect(invalidJson.status).toBe(400)
        expect(await invalidJson.text()).toBe("invalid json")
    })

    it.each([
        { name: "a null envelope", body: "null" },
        { name: "an array envelope", body: "[]" },
        { name: "a string envelope", body: '"payload"' },
        { name: "a number envelope", body: "42" },
        { name: "a boolean envelope", body: "true" },
        { name: "a null input", body: '{"input":null}' },
        { name: "an array input", body: '{"input":[]}' },
        { name: "a string input", body: '{"input":"value"}' },
        { name: "a number input", body: '{"input":42}' },
        { name: "a non-string method", body: '{"input":{"method":42}}' },
        { name: "a non-string root", body: '{"input":{"root":42}}' },
        { name: "a non-string expected_session", body: '{"input":{"expected_session":42}}' },
        { name: "a non-string parent", body: '{"input":{"parent":42}}' },
        { name: "an array params map", body: '{"input":{"params":[]}}' },
        { name: "a null params map", body: '{"input":{"params":null}}' },
        { name: "a string params map", body: '{"input":{"params":"value"}}' },
    ])("rejects $name before the board port with an invalid payload", async ({ body }) => {
        // Arrange
        const base = createBoardDataPort()
        let calls = 0
        const spied: BoardDataPort = {
            ...base,
            call(method, params) {
                calls += 1
                return base.call(method, params)
            },
        }
        const custom = await startPluginHostServer({ boardPort: spied })
        let status: number | undefined
        let text: string | undefined
        try {
            // Act
            const response = await fetch(`${custom.url}/api/rpc/oc-fleet/call`, { method: "POST", body })
            status = response.status
            text = await response.text()
        } finally {
            await custom.close()
        }

        // Assert
        expect({ status, text, calls }).toEqual({ status: 400, text: "invalid payload", calls: 0 })
    })

    it("serves an RPC call with narrowed optional string fields and params", async () => {
        // Arrange
        server.clearRpcCalls()
        const rpcUrl = `${server.url}/api/rpc/oc-fleet/call?location%5Bdirectory%5D=%2Fworkspace-narrowed`
        const body = JSON.stringify({
            input: {
                method: "board_tasks",
                params: {},
                root: "/workspace",
                expected_session: "ses_loop",
                parent: "T-0101",
            },
        })

        // Act
        const response = await fetch(rpcUrl, { method: "POST", body })

        // Assert
        expect(response.status).toBe(200)
        expect(server.rpcCalls()).toEqual([{ method: "call", inner: "board_tasks", directory: "/workspace-narrowed" }])
    })

    it("serves an RPC call whose input omits optional fields", async () => {
        // Arrange
        server.clearRpcCalls()
        const rpcUrl = `${server.url}/api/rpc/oc-fleet/call`

        // Act
        const response = await fetch(rpcUrl, {
            method: "POST",
            body: JSON.stringify({ input: { method: "board_tasks" } }),
        })

        // Assert
        expect(response.status).toBe(200)
        expect(server.rpcCalls()).toEqual([{ method: "call", inner: "board_tasks", directory: "" }])
    })

    it("rejects an unknown RPC method", async () => {
        // Arrange
        const unknownUrl = `${server.url}/api/rpc/oc-fleet/unknown`

        // Act
        const unknown = await fetch(unknownUrl, { method: "POST", body: "{}" })

        // Assert
        expect(unknown.status).toBe(404)
    })

    it("rejects a malformed plugin path encoding", async () => {
        // Arrange
        const malformedUrl = `${server.url}/plugin/%E0%A4%A.js`

        // Act
        const response = await fetch(malformedUrl)

        // Assert
        expect(response.status).toBe(404)
    })

    it("rejects a malformed RPC method encoding", async () => {
        // Arrange
        const malformedUrl = `${server.url}/api/rpc/oc-fleet/%E0%A4%A`

        // Act
        const response = await fetch(malformedUrl, { method: "POST", body: "{}" })

        // Assert
        expect(response.status).toBe(400)
    })

    it("returns an internal error when the board port throws", async () => {
        // Arrange
        const base = createBoardDataPort()
        const failing: BoardDataPort = {
            ...base,
            call() {
                throw new Error("boom")
            },
        }
        const custom = await startPluginHostServer({ boardPort: failing })
        let status: number | undefined
        let body: unknown
        try {
            // Act
            const response = await fetch(`${custom.url}/api/rpc/oc-fleet/call`, {
                method: "POST",
                body: JSON.stringify({ input: { method: "list" } }),
            })
            status = response.status
            body = await response.json()
        } finally {
            await custom.close()
        }

        // Assert
        expect({ status, body }).toEqual({ status: 500, body: { error: { message: "boom" }, message: "boom" } })
    })

    it("returns an internal error when the board port throws a non-Error value", async () => {
        // Arrange
        const base = createBoardDataPort()
        const failing: BoardDataPort = {
            ...base,
            call() {
                throw "plain boom"
            },
        }
        const custom = await startPluginHostServer({ boardPort: failing })
        let status: number | undefined
        let body: unknown
        try {
            // Act
            const response = await fetch(`${custom.url}/api/rpc/oc-fleet/call`, {
                method: "POST",
                body: JSON.stringify({ input: { method: "list" } }),
            })
            status = response.status
            body = await response.json()
        } finally {
            await custom.close()
        }

        // Assert
        expect({ status, body }).toEqual({
            status: 500,
            body: { error: { message: "plain boom" }, message: "plain boom" },
        })
    })

    it("starts a custom server and serves missing plugin files as not found", async () => {
        // Arrange
        const custom = await startPluginHostServer({ boardPort: createBoardDataPort() })
        let status: number | undefined
        try {
            // Act
            const response = await fetch(`${custom.url}/plugin/missing.js`)
            status = response.status
        } finally {
            await custom.close()
        }

        // Assert
        expect(status).toBe(404)
    })

    it("serves an unrecognized route as not found", async () => {
        // Arrange
        const unknownUrl = `${server.url}/unrecognized`

        // Act
        const response = await fetch(unknownUrl)

        // Assert
        expect(response.status).toBe(404)
        expect(await response.text()).toBe("not found")
    })
})

describe("rebase reconciliation guard (state-based static guard)", () => {
    it("keeps retired Inbox and Solid artifacts out of the plugin tree", () => {
        // Arrange
        const retiredPaths = [
            "dist/gui-experimental.cjs",
            "src/gui.tsx",
            "src/gui-attachments.ts",
            "src/gui-board.ts",
            "src/gui-controller.ts",
            "src/gui-dialog-body.tsx",
            "src/gui-ipc.ts",
            "src/gui-shell.ts",
            "test/e2e/desktop-solid-board.test.tsx",
            "test/e2e/fixtures/solid-board-host.html",
            "test/e2e/fixtures/solid-board-host.tsx",
            "test/e2e/harness/solid-board-bundle.ts",
            "test/e2e/solid-board-bundle.test.tsx",
            "test/e2e/visual/baselines/tui/tui-inbox.svg",
            "test/e2e/visual/baselines/tui/tui-inbox.txt",
            "vite.config.ts",
        ]

        // Act
        const present = retiredPaths.filter((path) => existsSync(join(process.cwd(), path)))

        // Assert
        expect(present).toEqual([])
    })
})

describe("tagged board fixture (contract tests)", () => {
    it("serves tagged tasks through the board RPC with tag names", () => {
        // Arrange
        const port = createBoardDataPort({ state: "tagged" })

        // Act
        const output = boardRpcOutput(port, "call", { method: "board_tasks" }) as {
            result: { id: string; tags?: string[] }[]
        }

        // Assert
        const tagged = output.result.filter((task) => (task.tags ?? []).length > 0)
        expect(tagged.map((task) => [task.id, task.tags])).toEqual([
            ["T-0101", ["gui", "harness"]],
            ["T-0102", ["gui"]],
            ["T-0103", ["a-very-long-tag-name-that-must-not-overflow", "gui", "harness"]],
        ])
    })

    it("serves the default populated fixture with empty tag lists", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const output = boardRpcOutput(port, "call", { method: "board_tasks" }) as {
            result: { tags?: string[] }[]
        }

        // Assert
        expect(output.result.map((task) => task.tags)).toEqual(output.result.map(() => []))
    })
})

describe("Desktop GUI browser executable resolution", () => {
    describe.skipIf(process.platform === "win32")("default executable predicate", () => {
        const cases = ["directory", "plain-file", "executable-file", "missing"] as const
        it.each(cases)("classifies a %s", (kind) => {
            // Arrange
            const dir = mkdtempSync(join(tmpdir(), "oc-fleet-browser-"))
            const path = join(dir, kind)
            if (kind === "directory") mkdirSync(path)
            if (kind === "plain-file") writeFileSync(path, "x", { mode: 0o644 })
            if (kind === "executable-file") {
                writeFileSync(path, "x")
                chmodSync(path, 0o755)
            }

            // Act
            let accepted: boolean
            try {
                accepted = isExecutableFile(path)
            } finally {
                rmSync(dir, { recursive: true, force: true })
            }

            // Assert
            expect(accepted).toBe(kind === "executable-file")
        })
    })

    it.each(["OPENCODE_GUI_BROWSER", "CHROME_PATH"])("ignores a relative %s override", (name) => {
        // Arrange
        const env = { [name]: "./browser" }

        // Act
        const executable = findChromeExecutable("win32", env, (path) => path === "./browser")

        // Assert
        expect(executable).toBeUndefined()
    })

    it("uses OPENCODE_GUI_BROWSER when it exists", () => {
        // Arrange
        const env = { OPENCODE_GUI_BROWSER: "/custom/chrome" }

        // Act
        const executable = findChromeExecutable("darwin", env, (path) => path === "/custom/chrome")

        // Assert
        expect(executable).toBe("/custom/chrome")
    })

    it("uses CHROME_PATH when OPENCODE_GUI_BROWSER is absent", () => {
        // Arrange
        const env = { CHROME_PATH: "/custom/chrome" }

        // Act
        const executable = findChromeExecutable("win32", env, (path) => path === "/custom/chrome")

        // Assert
        expect(executable).toBe("/custom/chrome")
    })

    it("prefers OPENCODE_GUI_BROWSER over CHROME_PATH when both exist", () => {
        // Arrange
        const env = { OPENCODE_GUI_BROWSER: "/custom/opencode-browser", CHROME_PATH: "/custom/chrome" }

        // Act
        const executable = findChromeExecutable(
            "darwin",
            env,
            (path) => path === "/custom/opencode-browser" || path === "/custom/chrome",
        )

        // Assert
        expect(executable).toBe("/custom/opencode-browser")
    })

    it("falls back to CHROME_PATH when OPENCODE_GUI_BROWSER does not exist", () => {
        // Arrange
        const env = { OPENCODE_GUI_BROWSER: "/missing/opencode-browser", CHROME_PATH: "/custom/chrome" }

        // Act
        const executable = findChromeExecutable("darwin", env, (path) => path === "/custom/chrome")

        // Assert
        expect(executable).toBe("/custom/chrome")
    })

    it("falls back to platform candidates", () => {
        // Arrange
        const candidate = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
        const exists = (path: string) => path === candidate

        // Act
        const executable = findChromeExecutable("darwin", {}, exists)

        // Assert
        expect(executable).toBe(candidate)
    })

    it("reports availability when a platform browser exists", () => {
        // Arrange
        const candidate = "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"

        // Act
        const supported = supportsRealDesktopGuiHost("darwin", {}, (path) => path === candidate)

        // Assert
        expect(supported).toBe(true)
    })

    it("reports unavailability when no browser exists", () => {
        // Arrange
        const platform = "linux" as const

        // Act
        const available = supportsRealDesktopGuiHost(platform, {}, () => false)

        // Assert
        expect(available).toBe(false)
    })

    it("uses a named failure class for unavailability", () => {
        // Arrange
        const error = new DesktopGuiHostUnavailableError("missing browser")

        // Act
        const name = error.name

        // Assert
        expect(name).toBe("DesktopGuiHostUnavailableError")
    })

    it("finds no browser on an unsupported platform", () => {
        // Arrange
        const platform = "win32" as const

        // Act
        const executable = findChromeExecutable(platform, {}, () => false)

        // Assert
        expect(executable).toBeUndefined()
    })

    it("ignores a missing browser override", () => {
        // Arrange
        const env = { OPENCODE_GUI_BROWSER: "/missing/browser" }

        // Act
        const executable = findChromeExecutable("darwin", env, () => false)

        // Assert
        expect(executable).toBeUndefined()
    })
})

describe("Desktop GUI interaction test timeouts", () => {
    it("keeps hook and test timeouts above a slow browser launch timeout", () => {
        // Arrange
        const launchTimeoutMs = 30000

        // Act
        const budgets = desktopGuiTimeouts(launchTimeoutMs)

        // Assert
        expect(budgets.launchTimeoutMs).toBe(launchTimeoutMs)
        expect(budgets.testTimeoutMs).toBeGreaterThan(launchTimeoutMs)
        expect(budgets.hookTimeoutMs).toBeGreaterThan(launchTimeoutMs)
    })
})

describe("Desktop GUI CDP target probing", () => {
    it("selects the first page target with a WebSocket URL", () => {
        // Arrange
        const targets: CdpTarget[] = [
            { type: "worker", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/worker/1" },
            { type: "page" },
            { type: "page", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/page/1" },
            { type: "page", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/page/2" },
        ]

        // Act
        const url = findPageWebSocketUrl(targets)

        // Assert
        expect(url).toBe("ws://127.0.0.1:9222/devtools/page/1")
    })

    it("returns undefined when no page target exists", () => {
        // Arrange
        const targets: CdpTarget[] = [{ type: "worker", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/worker/1" }]

        // Act
        const url = findPageWebSocketUrl(targets)

        // Assert
        expect(url).toBeUndefined()
    })

    it("reads CDP targets from a successful HTTP response", async () => {
        // Arrange
        const targets: CdpTarget[] = [{ type: "page", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/page/1" }]
        const http = () => Promise.resolve({ ok: true, json: () => Promise.resolve(targets) })

        // Act
        const result = await probeCdpTargets(9222, http)

        // Assert
        expect(result).toEqual(targets)
    })

    it("returns undefined for a non-ok CDP HTTP response", async () => {
        // Arrange
        const http = () => Promise.resolve({ ok: false, json: () => Promise.resolve([]) })

        // Act
        const result = await probeCdpTargets(9222, http)

        // Assert
        expect(result).toBeUndefined()
    })

    it("fails immediately when the browser host has already exited", async () => {
        // Arrange
        const child = { exitCode: 1, signalCode: null }

        // Act
        const wait = waitForPageTarget(9222, 100, child)

        // Assert
        await expect(wait).rejects.toBeInstanceOf(DesktopGuiHostUnavailableError)
    })

    it("fails immediately when the browser host exited by signal", async () => {
        // Arrange
        const child = { exitCode: null, signalCode: "SIGKILL" as const }

        // Act
        const wait = waitForPageTarget(9222, 100, child)

        // Assert
        await expect(wait).rejects.toThrow("browser host exited before debugging target")
    })

    it("retries a failed probe and returns the page target", async () => {
        // Arrange
        let now = 0
        let calls = 0
        const sleeps: number[] = []
        const options = {
            probe: () => {
                calls += 1
                if (calls === 1) return Promise.reject(new Error("not listening"))
                return Promise.resolve([{ type: "page", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/page/1" }])
            },
            pollIntervalMs: 25,
            sleep: (ms: number) => {
                sleeps.push(ms)
                now += ms
                return Promise.resolve()
            },
            now: () => now,
        }
        const child = { exitCode: null, signalCode: null }

        // Act
        const url = await waitForPageTarget(9222, 100, child, options)

        // Assert
        expect(url).toBe("ws://127.0.0.1:9222/devtools/page/1")
        expect(calls).toBe(2)
        expect(sleeps).toEqual([25])
    })

    it("polls past responses without a usable page target", async () => {
        // Arrange
        let now = 0
        let calls = 0
        const responses: (CdpTarget[] | undefined)[] = [
            undefined,
            [{ type: "worker", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/worker/1" }],
            [{ type: "page", webSocketDebuggerUrl: "ws://127.0.0.1:9222/devtools/page/1" }],
        ]
        const options = {
            probe: (): Promise<CdpTarget[] | undefined> => Promise.resolve(responses[calls++]),
            pollIntervalMs: 25,
            sleep: (ms: number) => {
                now += ms
                return Promise.resolve()
            },
            now: () => now,
        }
        const child = { exitCode: null, signalCode: null }

        // Act
        const url = await waitForPageTarget(9222, 100, child, options)

        // Assert
        expect(url).toBe("ws://127.0.0.1:9222/devtools/page/1")
        expect(calls).toBe(3)
    })

    it("fails after the target wait deadline passes", async () => {
        // Arrange
        let now = 0
        const options = {
            probe: (): Promise<CdpTarget[] | undefined> => Promise.resolve([]),
            pollIntervalMs: 25,
            sleep: (ms: number) => {
                now += ms
                return Promise.resolve()
            },
            now: () => now,
        }
        const child = { exitCode: null, signalCode: null }

        // Act
        const wait = waitForPageTarget(9222, 50, child, options)

        // Assert
        await expect(wait).rejects.toThrow("browser host did not expose a page target")
        expect(now).toBe(50)
    })
})

class FakeProcess implements TerminableProcess {
    exitCode: number | null = null
    signalCode: NodeJS.Signals | null = null
    readonly signals: NodeJS.Signals[] = []
    private listeners: (() => void)[] = []
    private readonly onSignal: (signal: NodeJS.Signals, exit: (signal: NodeJS.Signals | null) => void) => void

    constructor(onSignal: (signal: NodeJS.Signals, exit: (signal: NodeJS.Signals | null) => void) => void) {
        this.onSignal = onSignal
    }

    once(_event: "exit", listener: () => void): this {
        this.listeners.push(listener)
        return this
    }

    off(_event: "exit", listener: () => void): this {
        this.listeners = this.listeners.filter((entry) => entry !== listener)
        return this
    }

    kill(signal: NodeJS.Signals): boolean {
        this.signals.push(signal)
        this.onSignal(signal, (exitSignal) => {
            this.exit(exitSignal)
        })
        return true
    }

    exit(signal: NodeJS.Signals | null): void {
        if (signal === null) this.exitCode = 0
        else this.signalCode = signal
        const listeners = this.listeners
        this.listeners = []
        for (const listener of listeners) listener()
    }
}

describe("Desktop GUI browser host process termination", () => {
    it("returns without signaling a process that already exited by code", async () => {
        // Arrange
        const child = new FakeProcess(() => undefined)
        child.exitCode = 0

        // Act
        await terminateProcess(child)

        // Assert
        expect(child.signals).toEqual([])
    })

    it("returns without signaling a process that already exited by signal", async () => {
        // Arrange
        const child = new FakeProcess(() => undefined)
        child.signalCode = "SIGTERM"

        // Act
        await terminateProcess(child, { gracefulTimeoutMs: 5, forceTimeoutMs: 5 })

        // Assert
        expect(child.signals).toEqual([])
    })

    it("stops when the process exits synchronously on SIGTERM", async () => {
        // Arrange
        const child = new FakeProcess((signal, exit) => {
            if (signal === "SIGTERM") exit("SIGTERM")
        })

        // Act
        await terminateProcess(child, { gracefulTimeoutMs: 200, forceTimeoutMs: 200 })

        // Assert
        expect(child.signals).toEqual(["SIGTERM"])
    })

    it("waits for an asynchronous graceful exit on SIGTERM", async () => {
        // Arrange
        const child = new FakeProcess((signal, exit) => {
            if (signal === "SIGTERM")
                setTimeout(() => {
                    exit("SIGTERM")
                }, 0)
        })

        // Act
        await terminateProcess(child, { gracefulTimeoutMs: 200, forceTimeoutMs: 200 })

        // Assert
        expect(child.signals).toEqual(["SIGTERM"])
    })

    it("escalates to SIGKILL when SIGTERM does not stop the process", async () => {
        // Arrange
        const child = new FakeProcess((signal, exit) => {
            if (signal === "SIGKILL")
                setTimeout(() => {
                    exit("SIGKILL")
                }, 0)
        })

        // Act
        await terminateProcess(child, { gracefulTimeoutMs: 5, forceTimeoutMs: 200 })

        // Assert
        expect(child.signals).toEqual(["SIGTERM", "SIGKILL"])
    })

    it("fails when the process ignores both termination signals", async () => {
        // Arrange
        const child = new FakeProcess(() => undefined)

        // Act
        const termination = terminateProcess(child, { gracefulTimeoutMs: 5, forceTimeoutMs: 5 })

        // Assert
        await expect(termination).rejects.toThrow("browser host process did not exit")
        expect(child.signals).toEqual(["SIGTERM", "SIGKILL"])
    })
})

describe("Desktop GUI browser host profile removal", () => {
    it("removes a temporary profile directory with the default remover", async () => {
        // Arrange
        const dir = mkdtempSync(join(tmpdir(), "oc-fleet-gui-test-"))
        writeFileSync(join(dir, "Preferences"), "{}")

        // Act
        await removeProfileDirectory(dir)

        // Assert
        expect(existsSync(dir)).toBe(false)
    })

    it("retries a transient removal failure with the default sleep", async () => {
        // Arrange
        let calls = 0
        const remove = () => {
            calls += 1
            if (calls === 1) throw new Error("ENOTEMPTY")
        }

        // Act
        await removeProfileDirectory("/profile", { attempts: 2, retryDelayMs: 1, remove })

        // Assert
        expect(calls).toBe(2)
    })

    it("fails after exhausting profile removal attempts", async () => {
        // Arrange
        const sleeps: number[] = []
        const remove = () => {
            throw new Error("ENOTEMPTY")
        }
        const sleep = (ms: number) => {
            sleeps.push(ms)
            return Promise.resolve()
        }

        // Act
        const removal = removeProfileDirectory("/profile", { attempts: 2, retryDelayMs: 5, remove, sleep })

        // Assert
        await expect(removal).rejects.toThrow("ENOTEMPTY")
        expect(sleeps).toEqual([5])
    })
})

describe("Desktop GUI browser host cleanup ordering", () => {
    it("closes the socket, terminates the process, and removes the profile in order", async () => {
        // Arrange
        const events: string[] = []
        const steps: BrowserHostCleanup = {
            closeSocket: () => {
                events.push("close-socket")
            },
            terminate: () => {
                events.push("terminate")
                return Promise.resolve()
            },
            removeProfile: () => {
                events.push("remove-profile")
                return Promise.resolve()
            },
        }

        // Act
        await cleanupBrowserHost(steps)

        // Assert
        expect(events).toEqual(["close-socket", "terminate", "remove-profile"])
    })

    it("continues teardown when closing the socket fails", async () => {
        // Arrange
        const events: string[] = []
        const steps: BrowserHostCleanup = {
            closeSocket: () => {
                throw new Error("already closed")
            },
            terminate: () => {
                events.push("terminate")
                return Promise.resolve()
            },
            removeProfile: () => {
                events.push("remove-profile")
                return Promise.resolve()
            },
        }

        // Act
        await cleanupBrowserHost(steps)

        // Assert
        expect(events).toEqual(["terminate", "remove-profile"])
    })

    it("still removes the profile when termination fails", async () => {
        // Arrange
        const events: string[] = []
        const steps: BrowserHostCleanup = {
            closeSocket: () => undefined,
            terminate: () => Promise.reject(new Error("termination failed")),
            removeProfile: () => {
                events.push("remove-profile")
                return Promise.resolve()
            },
        }

        // Act
        const cleanup = cleanupBrowserHost(steps)

        // Assert
        await expect(cleanup).rejects.toThrow("termination failed")
        expect(events).toEqual(["remove-profile"])
    })

    it("propagates profile removal failures", async () => {
        // Arrange
        const steps: BrowserHostCleanup = {
            closeSocket: () => undefined,
            terminate: () => Promise.resolve(),
            removeProfile: () => Promise.reject(new Error("removal failed")),
        }

        // Act
        const cleanup = cleanupBrowserHost(steps)

        // Assert
        await expect(cleanup).rejects.toThrow("removal failed")
    })
})

interface FixtureDialogService {
    Open(id: string, data?: Record<string, unknown>): void
    PromptAsync(options?: { title?: string; initial?: string; placeholder?: string }): Promise<string | null>
    ConfirmAsync(options?: { title?: string; body?: string; confirmLabel?: string }): Promise<boolean>
    AlertAsync(options?: { title?: string; body?: string }): Promise<void>
}

interface FixtureToastService {
    Show(options?: { title?: string; body?: string }): void
}

interface FixtureHostWindow {
    fetch: (input: string, init?: RequestInit) => Promise<Response>
    eval: (source: string) => void
    Function: typeof Function
    document: Document
    Event: typeof Event
    __fleetHost?: {
        ready: boolean
        error: string
        commands: string[]
        panelId: string
        dialogId: string
        dialog: FixtureDialogService
        toast: FixtureToastService
        dismissDialog: () => string | null
        layout?: {
            Narrow(): boolean
        }
        state?: {
            tabs: { sessionId: string }[]
            routedSession: { id: string; directory: string } | null
        }
    }
}

interface FixtureHost {
    browser: FixtureHostWindow
    close: () => void
}

type FixtureHostBridge = NonNullable<FixtureHostWindow["__fleetHost"]>

function fixtureHost(browser: FixtureHostWindow): FixtureHostBridge {
    if (!browser.__fleetHost) throw new Error("fixture host is not ready")
    return browser.__fleetHost
}

function fixtureElement(browser: FixtureHostWindow, selector: string): Element {
    const element = browser.document.querySelector(selector)
    if (element === null) throw new Error(`missing fixture element: ${selector}`)
    return element
}

function isButtonElement(element: Element): element is HTMLButtonElement {
    return element.tagName === "BUTTON"
}

function fixtureButton(browser: FixtureHostWindow, selector: string): HTMLButtonElement {
    const element = fixtureElement(browser, selector)
    if (!isButtonElement(element)) throw new Error(`fixture element is not a button: ${selector}`)
    return element
}

async function bootFixtureHost(server: PluginHostServer, page = "/"): Promise<FixtureHost> {
    const dom = new JSDOM('<!doctype html><html><body><div id="host"></div></body></html>', {
        url: new URL(page, server.url).href,
        runScripts: "dangerously",
    })
    const browser = dom.window as unknown as FixtureHostWindow
    const nodeFetch = globalThis.fetch
    browser.fetch = (input, init) => nodeFetch(new URL(input, server.url), init)
    const forbidStringCompilation = (): never => {
        throw new Error("runtime string compilation is forbidden")
    }
    Object.defineProperty(dom.window, "eval", { value: forbidStringCompilation, configurable: true })
    Object.defineProperty(dom.window, "Function", { value: forbidStringCompilation, configurable: true })
    try {
        const source = await (await nodeFetch(`${server.url}/fixture/plugin-host.js`)).text()
        const script = browser.document.createElement("script")
        script.textContent = source
        browser.document.body.append(script)
        const deadline = Date.now() + 5000
        while (browser.__fleetHost?.ready !== true) {
            if (browser.__fleetHost?.error) throw new Error(browser.__fleetHost.error)
            if (Date.now() > deadline) throw new Error("fixture host did not become ready")
            await new Promise((resolve) => setTimeout(resolve, 10))
        }
        return {
            browser,
            close: () => {
                dom.window.close()
            },
        }
    } catch (error) {
        dom.window.close()
        throw error
    }
}

async function waitForFixtureElement(browser: FixtureHostWindow, selector: string): Promise<Element> {
    const deadline = Date.now() + 5000
    while (Date.now() < deadline) {
        const element = browser.document.querySelector(selector)
        if (element) return element
        await new Promise((resolve) => setTimeout(resolve, 10))
    }
    throw new Error(`missing fixture element: ${selector}`)
}

describe("Desktop GUI browser fixture host adapter contract", () => {
    let server: PluginHostServer

    beforeAll(async () => {
        server = await startPluginHostServer()
    })

    afterAll(async () => {
        await server.close()
    })

    // Contract: the exported package runtime registers its window, panes, and
    // every active action through the browser fixture host loader.
    it("registers the actual package window through the exported runtime", async () => {
        // Arrange / Act: boot the package window through the fixture host loader.
        let fixture: FixtureHost | undefined
        let registration: { commands: string[]; panelId: string; dialogId: string } | undefined
        try {
            fixture = await bootFixtureHost(server)
            const host = fixture.browser.__fleetHost
            if (host) {
                registration = { commands: host.commands, panelId: host.panelId, dialogId: host.dialogId }
            }
        } finally {
            fixture?.close()
        }

        // Assert
        expect(registration).toEqual({
            commands: ["open", "view", "run", "add", "pause", "resume", "context"],
            panelId: "fleet",
            dialogId: "board",
        })
    })

    // Contract: a differently named manifest entry must reach the browser
    // loader through the harness URL with no hard-coded source filename.
    it("loads a differently named manifest entry through the harness URL", async () => {
        // Arrange
        const packageFixture = createRenamedEntryGuiPackage()
        const custom = await startPluginHostServer({ packageRoot: packageFixture.root })
        let fixture: FixtureHost | undefined
        let registration: { commands: string[]; panelId: string; dialogId: string } | undefined
        try {
            // Act
            fixture = await bootFixtureHost(custom)
            const host = fixture.browser.__fleetHost
            if (host) {
                registration = { commands: host.commands, panelId: host.panelId, dialogId: host.dialogId }
            }
        } finally {
            fixture?.close()
            await custom.close()
            packageFixture.cleanup()
        }

        // Assert
        expect(registration).toMatchObject({ panelId: "fleet", dialogId: "board" })
        expect(registration?.commands).toContain("custom-entry-marker")
    })

    it("boots the manifest contract and entry without runtime string compilation", async () => {
        // Arrange
        const packageFixture = createContractGuiPackage("9.99")
        const custom = await startPluginHostServer({ packageRoot: packageFixture.root })
        let fixture: FixtureHost | undefined
        let registration: { commands: string[]; panelId: string; dialogId: string; error: string } | undefined
        try {
            // Act
            fixture = await bootFixtureHost(custom)
            const host = fixture.browser.__fleetHost
            if (host) {
                registration = {
                    commands: host.commands,
                    panelId: host.panelId,
                    dialogId: host.dialogId,
                    error: host.error,
                }
            }
        } finally {
            fixture?.close()
            await custom.close()
            packageFixture.cleanup()
        }

        // Assert
        expect(registration?.error).toBe("")
        expect(registration).toMatchObject({ panelId: "fleet", dialogId: "board" })
        expect(registration?.commands).toContain("contract-marker")
    })

    it.each(["inbox", "sidebar", "unknown-mode"])(
        "rejects the %s fixture mode without falling back to a default layout",
        async (mode) => {
            // Arrange
            const custom = await startPluginHostServer()

            // Act / Assert
            try {
                await expect(bootFixtureHost(custom, `/?mode=${mode}`)).rejects.toThrow(
                    `unsupported fixture mode: ${mode}`,
                )
            } finally {
                await custom.close()
            }
        },
    )

    it("opens the side panel in the side fixture mode", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server, "/?mode=side")
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        let panelOpen: boolean
        let dialogOpen: boolean
        let layoutNarrow: boolean | undefined
        let tabs: { sessionId: string }[] | undefined
        let routedSession: { id: string; directory: string } | null | undefined
        try {
            // Act
            open.click()
            await waitForFixtureElement(fixture.browser, '[data-key="fleet-card-T-0101"]')

            // Observe
            panelOpen = fixture.browser.document.querySelector('[data-key="host-panel"]') !== null
            dialogOpen = fixture.browser.document.querySelector('[data-key="host-dialog-board"]') !== null
            const host = fixtureHost(fixture.browser)
            layoutNarrow = host.layout?.Narrow()
            tabs = host.state?.tabs
            routedSession = host.state?.routedSession
        } finally {
            fixture.close()
        }

        // Assert
        expect(panelOpen).toBe(true)
        expect(dialogOpen).toBe(false)
        expect(layoutNarrow).toBe(false)
        expect(tabs).toEqual([{ sessionId: "ses_main" }])
        expect(routedSession).toEqual({ id: "ses_main", directory: "/workspace" })
    })

    it("opens a narrow popup fixture with no shell tab", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server, "/?mode=popup")
        let layoutNarrow: boolean | undefined
        let tabs: { sessionId: string }[] | undefined
        let routedSession: { id: string; directory: string } | null | undefined
        try {
            // Act
            const host = fixtureHost(fixture.browser)
            layoutNarrow = host.layout?.Narrow()
            tabs = host.state?.tabs
            routedSession = host.state?.routedSession
        } finally {
            fixture.close()
        }

        // Assert
        expect(layoutNarrow).toBe(true)
        expect(tabs).toEqual([])
        expect(routedSession).toEqual({ id: "ses_main", directory: "/workspace" })
    })

    it("opens the no-session fixture with a shell tab and no routed session", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server, "/?mode=no-session")
        let layoutNarrow: boolean | undefined
        let tabs: { sessionId: string }[] | undefined
        let routedSession: { id: string; directory: string } | null | undefined
        try {
            // Act
            const host = fixtureHost(fixture.browser)
            layoutNarrow = host.layout?.Narrow()
            tabs = host.state?.tabs
            routedSession = host.state?.routedSession
        } finally {
            fixture.close()
        }

        // Assert
        expect(layoutNarrow).toBe(false)
        expect(tabs).toEqual([{ sessionId: "ses_main" }])
        expect(routedSession).toBeNull()
    })

    it("forces a popup for a wide session with no shell tab", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server, "/?mode=no-shell-tab")
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        let dialogOpen: boolean
        let panelOpen: boolean
        let switchLabel: string | null | undefined
        let switchDisabled: string | null | undefined
        let layoutNarrow: boolean | undefined
        let tabs: { sessionId: string }[] | undefined
        let routedSession: { id: string; directory: string } | null | undefined
        try {
            // Act
            open.click()
            await waitForFixtureElement(fixture.browser, '[data-key="fleet-card-T-0101"]')

            // Observe
            dialogOpen = fixture.browser.document.querySelector('[data-key="host-dialog-board"]') !== null
            panelOpen = fixture.browser.document.querySelector('[data-key="host-panel"]') !== null
            const viewSwitch = fixture.browser.document.querySelector('[data-key="fleet-switch-view"]')
            switchLabel = viewSwitch?.textContent
            switchDisabled = viewSwitch?.getAttribute("data-disabled")
            const host = fixtureHost(fixture.browser)
            layoutNarrow = host.layout?.Narrow()
            tabs = host.state?.tabs
            routedSession = host.state?.routedSession
        } finally {
            fixture.close()
        }

        // Assert
        expect(dialogOpen).toBe(true)
        expect(panelOpen).toBe(false)
        expect(switchLabel).toBe("Popup only")
        expect(switchDisabled).toBe("true")
        expect(layoutNarrow).toBe(false)
        expect(tabs).toEqual([])
        expect(routedSession).toEqual({ id: "ses_main", directory: "/workspace" })
    })

    it("opens the board panel through the emulated command service", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        let title: string | null
        let cards: string[]
        let panelOpen: boolean
        try {
            // Act
            open.click()
            await waitForFixtureElement(fixture.browser, '[data-key="fleet-card-T-0101"]')

            // Observe
            title = fixture.browser.document.querySelector('[data-key="fleet-title"]')?.textContent ?? null
            cards = Array.from(
                fixture.browser.document.querySelectorAll(
                    '[data-key="fleet-column-backlog"] [data-key^="fleet-card-"]',
                ),
            )
                .map((element) => (element as HTMLElement).dataset.key ?? "")
                .filter((key) => /^fleet-card-T-\d+$/.test(key))
            panelOpen = fixture.browser.document.querySelector('[data-key="host-panel"]') !== null
        } finally {
            fixture.close()
        }

        // Assert
        expect(title).toBe("Fleet board")
        expect(cards).toEqual(["fleet-card-T-0102", "fleet-card-T-0103", "fleet-card-T-0101"])
        expect(panelOpen).toBe(true)
    })

    it("opens the sort choices dialog through the emulated select service", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        open.click()
        await waitForFixtureElement(fixture.browser, '[data-key="fleet-card-T-0101"]')
        const sort = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="fleet-sort-backlog"]',
        )) as HTMLButtonElement
        let title: string | null
        let dialogOpen: boolean
        try {
            // Act
            sort.click()
            await waitForFixtureElement(fixture.browser, '[data-key="host-select-dialog"]')

            // Observe
            title = fixture.browser.document.querySelector('[data-key="host-select-title"]')?.textContent ?? null
            dialogOpen = fixture.browser.document.querySelector('[data-key="host-select-dialog"]') !== null
        } finally {
            fixture.close()
        }

        // Assert
        expect(title).toBe("Sort Backlog")
        expect(dialogOpen).toBe(true)
    })

    it("dismisses the task detail dialog when the host dismisses it", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        open.click()
        const card = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="fleet-card-T-0101"]',
        )) as HTMLButtonElement
        card.click()
        await waitForFixtureElement(fixture.browser, '[data-key="host-dialog-task"]')
        await waitForFixtureElement(fixture.browser, '[data-key="fleet-detail"]')
        let dismissedId: string | null
        let overlayPresent: boolean
        let columnsPresent: boolean
        try {
            // Act
            dismissedId = fixtureHost(fixture.browser).dismissDialog()

            // Observe
            overlayPresent = fixture.browser.document.querySelector('[data-key="host-dialog-task"]') !== null
            columnsPresent = fixture.browser.document.querySelector('[data-key="fleet-columns"]') !== null
        } finally {
            fixture.close()
        }

        // Assert
        expect(dismissedId).toBe("task")
        expect(overlayPresent).toBe(false)
        expect(columnsPresent).toBe(true)
    })

    it("opens the task dialog without stale detail after host dismissal", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        const open = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="host-command-open"]',
        )) as HTMLButtonElement
        open.click()
        const card = (await waitForFixtureElement(
            fixture.browser,
            '[data-key="fleet-card-T-0101"]',
        )) as HTMLButtonElement
        card.click()
        await waitForFixtureElement(fixture.browser, '[data-key="host-dialog-task"]')
        await waitForFixtureElement(fixture.browser, '[data-key="fleet-detail"]')
        fixtureHost(fixture.browser).dismissDialog()
        await new Promise((resolve) => setTimeout(resolve, 20))
        let overlayPresent: boolean
        let detailPresent: boolean
        try {
            // Act
            fixtureHost(fixture.browser).dialog.Open("task", {
                sessionId: "ses_main",
                directory: "/repo",
            })

            // Observe
            overlayPresent = fixture.browser.document.querySelector('[data-key="host-dialog-task"]') !== null
            detailPresent = fixture.browser.document.querySelector('[data-key="fleet-detail"]') !== null
        } finally {
            fixture.close()
        }

        // Assert
        expect(overlayPresent).toBe(true)
        expect(detailPresent).toBe(false)
    })

    it("resolves a prompt dialog with the current input value", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const pending = dialog.PromptAsync({ title: "Prompt title", initial: "initial value" })
            const input = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="host-prompt-input"]',
            )) as HTMLInputElement
            input.value = "typed value"

            // Act
            const confirm = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="host-prompt-confirm"]',
            )) as HTMLButtonElement
            confirm.click()

            // Assert
            expect(await pending).toBe("typed value")
        } finally {
            fixture.close()
        }
    })

    it("resolves the typed prompt value after a re-render while the prompt is open", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const pending = dialog.PromptAsync({ title: "Prompt title" })
            const input = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="host-prompt-input"]',
            )) as HTMLInputElement
            fixtureHost(fixture.browser).toast.Show({ title: "Refresh" })
            input.value = "typed value"
            input.dispatchEvent(new fixture.browser.Event("input", { bubbles: true }))
            const confirm = fixtureButton(fixture.browser, '[data-key="host-prompt-confirm"]')

            // Act
            confirm.click()

            // Assert
            expect(await pending).toBe("typed value")
        } finally {
            fixture.close()
        }
    })

    it("keeps the typed prompt input value when another re-render occurs", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            void dialog.PromptAsync({ title: "Prompt title" })
            const input = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="host-prompt-input"]',
            )) as HTMLInputElement
            fixtureHost(fixture.browser).toast.Show({ title: "First refresh" })
            input.value = "typed value"
            input.dispatchEvent(new fixture.browser.Event("input", { bubbles: true }))

            // Act
            fixtureHost(fixture.browser).toast.Show({ title: "Second refresh" })

            // Assert
            expect(fixture.browser.document.querySelector('[data-key="host-prompt-input"]')).toBe(input)
            expect(input.value).toBe("typed value")
        } finally {
            fixture.close()
        }
    })

    it("resolves a cancelled prompt dialog with null", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const pending = dialog.PromptAsync({ title: "Prompt title" })
            await waitForFixtureElement(fixture.browser, '[data-key="host-prompt-cancel"]')

            // Act
            const cancel = fixtureButton(fixture.browser, '[data-key="host-prompt-cancel"]')
            cancel.click()

            // Assert
            expect(await pending).toBeNull()
        } finally {
            fixture.close()
        }
    })

    it("resolves a confirm dialog with true when confirmed", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const confirmed = dialog.ConfirmAsync({ title: "Confirm title", body: "Confirm body" })
            await waitForFixtureElement(fixture.browser, '[data-key="host-confirm-confirm"]')

            // Act
            const confirm = fixtureButton(fixture.browser, '[data-key="host-confirm-confirm"]')
            confirm.click()

            // Assert
            expect(await confirmed).toBe(true)
        } finally {
            fixture.close()
        }
    })

    it("resolves a cancelled confirm dialog with false", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const confirmed = dialog.ConfirmAsync({ title: "Confirm title" })
            await waitForFixtureElement(fixture.browser, '[data-key="host-confirm-cancel"]')

            // Act
            const cancel = fixtureButton(fixture.browser, '[data-key="host-confirm-cancel"]')
            cancel.click()

            // Assert
            expect(await confirmed).toBe(false)
        } finally {
            fixture.close()
        }
    })

    it("renders an alert dialog and resolves it when dismissed", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const dialog = fixtureHost(fixture.browser).dialog
            const pending = dialog.AlertAsync({ title: "Alert title", body: "Alert body" })
            await waitForFixtureElement(fixture.browser, '[data-key="host-alert-confirm"]')

            // Act
            const confirm = fixtureButton(fixture.browser, '[data-key="host-alert-confirm"]')
            confirm.click()

            // Assert
            await expect(pending).resolves.toBeUndefined()
        } finally {
            fixture.close()
        }
    })

    it("renders a toast notification with its title and body", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const toast = fixtureHost(fixture.browser).toast

            // Act
            toast.Show({ title: "Saved", body: "Detail" })

            // Assert
            expect(fixture.browser.document.querySelector('[data-key="host-toast"]')?.textContent).toBe("Saved Detail")
        } finally {
            fixture.close()
        }
    })

    it("preserves keyed fixture elements across re-renders", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const command = await waitForFixtureElement(fixture.browser, '[data-key="host-command-open"]')

            // Act
            fixtureHost(fixture.browser).toast.Show({ title: "Saved" })

            // Assert
            expect(fixture.browser.document.querySelector('[data-key="host-command-open"]')).toBe(command)
            expect(fixture.browser.document.querySelector('[data-key="host-toast"]')?.textContent).toBe("Saved")
        } finally {
            fixture.close()
        }
    })

    it("keeps reused fixture controls interactive after a re-render", async () => {
        // Arrange
        const fixture = await bootFixtureHost(server)
        try {
            const open = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="host-command-open"]',
            )) as HTMLButtonElement
            open.click()
            await waitForFixtureElement(fixture.browser, '[data-key="fleet-card-T-0101"]')
            const toggle = (await waitForFixtureElement(
                fixture.browser,
                '[data-key="fleet-sort-link"]',
            )) as HTMLButtonElement
            const before = toggle.textContent
            fixtureHost(fixture.browser).toast.Show({ title: "Saved" })

            // Act
            toggle.click()

            // Assert
            expect(fixture.browser.document.querySelector('[data-key="fleet-sort-link"]')).toBe(toggle)
            expect(toggle.textContent).not.toBe(before)
        } finally {
            fixture.close()
        }
    })
})

describe("OpenCode TUI host bundle build script", () => {
    it("removes its staging directory and throws when the host build fails", async () => {
        // Arrange
        const { buildBundle } = await import("./fixtures/opencode-host/build.mjs")
        let stagingDir = ""

        // Act
        const building = buildBundle("/workspace", {
            build: (config) => {
                stagingDir = dirname(config.entrypoints[0])
                return Promise.resolve({ success: false, logs: ["synthetic build failure"], outputs: [] })
            },
        })

        // Assert
        await expect(building).rejects.toThrow("host bundle build failed")
        expect(stagingDir).not.toBe("")
        expect(existsSync(stagingDir)).toBe(false)
    })

    it("removes its staging directory and throws when the build returns no JavaScript output", async () => {
        // Arrange
        const { buildBundle } = await import("./fixtures/opencode-host/build.mjs")
        let stagingDir = ""

        // Act
        const building = buildBundle("/workspace", {
            build: (config) => {
                stagingDir = dirname(config.entrypoints[0])
                return Promise.resolve({ success: true, logs: [], outputs: [] })
            },
        })

        // Assert
        await expect(building).rejects.toThrow("host bundle build produced no JavaScript output")
        expect(stagingDir).not.toBe("")
        expect(existsSync(stagingDir)).toBe(false)
    })

    it("exits nonzero from the build script CLI after reporting the usage error", () => {
        // Arrange
        const bunBinary = join(process.cwd(), "node_modules/bun/bin/bun.exe")

        // Act
        const result = spawnSync(bunBinary, ["test/e2e/fixtures/opencode-host/build.mjs"], {
            cwd: process.cwd(),
            env: { ...process.env, OPENCODE_SRC: "" },
            encoding: "utf8",
        })

        // Assert
        expect(result.status).toBe(1)
        expect(result.stderr).toContain("usage:")
        expect(result.error).toBeUndefined()
    }, 20_000)
})

describe("installed OpenCode TUI host dependency (dependency contract tests)", () => {
    it("exports the real host providers and resolves slot claims through the installed package", () => {
        // Arrange
        const bunBinary = join(process.cwd(), "node_modules/bun/bin/bun.exe")
        const probe = [
            'import { Keymap, PanelHost, PluginSlotProvider, Slot, createPluginContext, resolveConfig, resolveSlots } from "opencode-tui-host";',
            "const render = () => null;",
            'const claim = { key: "oc-fleet.tui/board", plugin: "oc-fleet.tui", placement: { kind: "append", target: "session.panel" }, render };',
            'const resolved = resolveSlots({ paths: new Set(["session.panel"]), claims: [claim] });',
            'console.log(JSON.stringify({ exports: [Keymap, PanelHost, PluginSlotProvider, Slot, createPluginContext, resolveConfig].map((value) => typeof value), append: resolved.slotted.get("session.panel")?.append.map((item) => item.key), suppressed: resolved.suppressed.length, degraded: resolved.degraded.length }));',
        ].join("\n")

        // Act
        const result = spawnSync(bunBinary, ["-e", probe], { cwd: process.cwd(), encoding: "utf8" })

        // Assert
        expect(result.status).toBe(0)
        expect(result.stderr).toBe("")
        expect(JSON.parse(result.stdout) as unknown).toEqual({
            exports: ["object", "function", "function", "function", "function", "function"],
            append: ["oc-fleet.tui/board"],
            suppressed: 0,
            degraded: 0,
        })
    })
})

const fakeBrowser = join(process.cwd(), "test/e2e/fixtures/fake-browser.cjs")
const launchTestTimeout = 15000
const launchHookTimeout = 45000

function launchWithMode(mode: string, options: ChromeHostOptions = {}): Promise<DesktopGuiHost> {
    const previous = process.env.FAKE_BROWSER_MODE
    process.env.FAKE_BROWSER_MODE = mode
    return launchChromeGuiHost({ uiExecutionGuard: permitUiExecutionGuard, ...options }).finally(() => {
        if (previous === undefined) delete process.env.FAKE_BROWSER_MODE
        else process.env.FAKE_BROWSER_MODE = previous
    })
}

describe("Desktop GUI browser adapter contract (fake CDP host)", () => {
    let host: DesktopGuiHost

    beforeAll(async () => {
        // Omitting timeoutMs exercises the adapter's default launch budget.
        host = await launchWithMode("cdp-host", {
            executable: fakeBrowser,
            commandTimeoutMs: 5000,
        })
    }, launchHookTimeout)

    afterAll(async () => {
        await host.close()
    })

    it("navigates to a page and waits for the fixture host to be ready", async () => {
        // Arrange
        const url = "http://127.0.0.1/fixture"

        // Act
        const navigation = host.navigate(url)

        // Assert
        await expect(navigation).resolves.toBeUndefined()
    })

    it("reports a fixture host error after navigation", async () => {
        // Arrange
        const url = "http://127.0.0.1/?mode=error"

        // Act
        const navigation = host.navigate(url)

        // Assert
        await expect(navigation).rejects.toThrow("browser GUI host failed: test host error")
    })

    it("waits for a rendered key to exist", async () => {
        // Arrange
        const key = "fleet-title"

        // Act
        const wait = host.waitForKey(key)

        // Assert
        await expect(wait).resolves.toBeUndefined()
    })

    it("times out when a rendered key never appears", async () => {
        // Arrange
        const key = "missing-key"

        // Act
        const wait = host.waitForKey(key, 50)

        // Assert
        await expect(wait).rejects.toThrow("browser condition timed out")
    })

    it("reports an evaluation failure for an invalid selector", async () => {
        // Arrange
        const key = "\n"

        // Act
        const wait = host.waitForKey(key, 50)

        // Assert
        await expect(wait).rejects.toThrow("browser evaluation failed")
    })

    it("reports an existing rendered key", async () => {
        // Arrange
        const key = "fleet-title"

        // Act
        const exists = await host.exists(key)

        // Assert
        expect(exists).toBe(true)
    })

    it("reports a missing rendered key", async () => {
        // Arrange
        const key = "missing-key"

        // Act
        const exists = await host.exists(key)

        // Assert
        expect(exists).toBe(false)
    })

    it("reads text from a rendered key", async () => {
        // Arrange
        const key = "fleet-title"

        // Act
        const text = await host.text(key)

        // Assert
        expect(text).toBe("Fleet board")
    })

    it("reads an attribute from a rendered key", async () => {
        // Arrange
        const key = "fleet-title"

        // Act
        const value = await host.attribute(key, "data-state")

        // Assert
        expect(value).toBe("attribute:fleet-title")
    })

    it("measures the rectangle of a rendered key", async () => {
        // Arrange
        const key = "fleet-title"

        // Act
        const value = await host.rect(key)

        // Assert
        expect(value).toEqual({ x: 10, y: 20, width: 100, height: 40 })
    })

    it("rejects reading text from a missing key", async () => {
        // Arrange
        const key = "missing-key"

        // Act
        const text = host.text(key)

        // Assert
        await expect(text).rejects.toThrow("browser element not found: missing-key")
    })

    it("reads the rendered card order for a column", async () => {
        // Arrange
        const columnId = "backlog"

        // Act
        const order = await host.cardOrder(columnId)

        // Assert
        expect(order).toEqual(["T-0102", "T-0103", "T-0101"])
    })

    it("dispatches mouseMoved and mousePressed for pressKey", async () => {
        // Arrange
        const key = "fleet-sort-flip-backlog"

        // Act
        const press = host.pressKey(key)

        // Assert
        await expect(press).resolves.toBeUndefined()
    })

    it("dispatches mouseReleased for releaseKey", async () => {
        // Arrange
        const key = "fleet-sort-flip-backlog"

        // Act
        const release = host.releaseKey(key)

        // Assert
        await expect(release).resolves.toBeUndefined()
    })

    it("dispatches mouseMoved, mousePressed, and mouseReleased for clickKey", async () => {
        // Arrange
        const key = "fleet-sort-flip-backlog"

        // Act
        const click = host.clickKey(key)

        // Assert
        await expect(click).resolves.toBeUndefined()
    })

    it("dispatches mouseMoved and mouseWheel for wheelKey", async () => {
        // Arrange
        const key = "fleet-sort-flip-backlog"

        // Act
        await host.wheelKey(key, 120)
        const log =
            await host.evaluate<{ type: string; x: number; y: number; deltaX?: number; deltaY?: number }[]>(
                "__fakeMouseLog",
            )

        // Assert
        const [moved, wheel] = log.slice(-2)
        expect(moved).toMatchObject({ type: "mouseMoved", x: 60, y: 40 })
        expect(wheel).toEqual({ type: "mouseWheel", x: 60, y: 40, deltaX: 0, deltaY: 120 })
    })

    it("moves focus to a rendered key with focusKey", async () => {
        // Arrange
        const key = "fleet-sort-flip-backlog"

        // Act
        const focus = host.focusKey(key)

        // Assert
        await expect(focus).resolves.toBeUndefined()
    })

    it("rejects focusing a key the browser cannot focus", async () => {
        // Arrange
        const key = "missing-key"

        // Act
        const focus = host.focusKey(key)

        // Assert
        await expect(focus).rejects.toThrow("browser element cannot take focus: missing-key")
    })

    it("dispatches native key events for pressKeyboard", async () => {
        // Arrange
        const key = "PageDown"

        // Act
        await host.pressKeyboard(key)
        const log = await host.evaluate<{ type: string; key: string; vk: number }[]>("__fakeKeyLog")

        // Assert
        expect(log.slice(-2)).toEqual([
            { type: "keyDown", key: "PageDown", vk: 34 },
            { type: "keyUp", key: "PageDown", vk: 34 },
        ])
    })

    it("inserts text through the browser input path", async () => {
        // Arrange
        const text = "beta"

        // Act
        const typing = host.typeText(text)

        // Assert
        await expect(typing).resolves.toBeUndefined()
    })

    it("captures a screenshot through the browser page path", async () => {
        // Act
        const image = await host.screenshot()

        // Assert
        expect(image).toBe("iVBORw0KGgo=")
    })

    it("rejects a mouse interaction on a missing key", async () => {
        // Arrange
        const key = "missing-key"

        // Act
        const press = host.pressKey(key)

        // Assert
        await expect(press).rejects.toThrow("browser element not found: missing-key")
    })

    it("evaluates expressions in the page", async () => {
        // Arrange
        const expression = "globalThis.__fleetHost && globalThis.__fleetHost.ready === true"

        // Act
        const value = await host.evaluate<boolean>(expression)

        // Assert
        expect(value).toBe(true)
    })

    it("captures a PNG screenshot through CDP", async () => {
        // Arrange
        const expected = "iVBORw0KGgo="

        // Act
        const data = await host.screenshot()

        // Assert
        expect(data).toBe(expected)
    })
})

describe("Desktop GUI browser screenshot failure contract", () => {
    let host: DesktopGuiHost

    beforeAll(async () => {
        host = await launchWithMode("cdp-bad-screenshot", {
            executable: fakeBrowser,
            timeoutMs: 5000,
            commandTimeoutMs: 5000,
        })
    }, launchTestTimeout)

    afterAll(async () => {
        await host.close()
    })

    it("rejects a screenshot response without PNG data", async () => {
        // Arrange
        const capture = () => host.screenshot()

        // Act
        const screenshot = capture()

        // Assert
        await expect(screenshot).rejects.toThrow("browser screenshot failed")
    })
})

describe("CSS viewport override collaboration (recording CDP send)", () => {
    it("sends one non-mobile device metrics override for a requested viewport", async () => {
        // Arrange
        const calls: { method: string; params: Record<string, unknown> }[] = []
        const send = (method: string, params: Record<string, unknown> = {}) => {
            calls.push({ method, params })
            return Promise.resolve({})
        }

        // Act
        await applyViewport(send, { width: 1280, height: 330 })

        // Assert
        expect(calls).toEqual([
            {
                method: "Emulation.setDeviceMetricsOverride",
                params: { width: 1280, height: 330, deviceScaleFactor: 1, mobile: false },
            },
        ])
    })

    it("sends no CDP command when no viewport is requested", async () => {
        // Arrange
        const calls: { method: string; params: Record<string, unknown> }[] = []
        const send = (method: string, params: Record<string, unknown> = {}) => {
            calls.push({ method, params })
            return Promise.resolve({})
        }

        // Act
        await applyViewport(send)

        // Assert
        expect(calls).toEqual([])
    })
})

describe("Desktop GUI browser adapter CSS viewport launch contract", () => {
    it(
        "rejects an opt-in viewport launch when the browser rejects the override",
        async () => {
            // Arrange
            const options: ChromeHostOptions = {
                executable: fakeBrowser,
                timeoutMs: launchTestTimeout,
                viewport: { width: 1280, height: 330 },
            }
            let host: DesktopGuiHost | undefined
            let failure: unknown

            // Act
            try {
                host = await launchWithMode("cdp-host", options)
            } catch (error) {
                failure = error
            }

            // Assert
            if (host) await host.close()
            expect(host).toBeUndefined()
            expect(failure).toBeInstanceOf(Error)
            expect((failure as Error).message).toContain("Emulation.setDeviceMetricsOverride")
        },
        launchTestTimeout,
    )

    it(
        "launches without a viewport override by default",
        async () => {
            // Arrange
            const options: ChromeHostOptions = {
                executable: fakeBrowser,
                timeoutMs: launchTestTimeout,
                commandTimeoutMs: 5000,
            }

            // Act
            const host = await launchWithMode("cdp-host", options)

            // Assert
            expect(host).toBeDefined()
            await host.close()
        },
        launchTestTimeout,
    )
})

describe("Desktop GUI browser adapter failure classes", () => {
    it(
        "refuses to launch through the default environment guard when no isolation marker is set",
        async () => {
            // Arrange
            const previous = {
                marker: process.env[UI_ISOLATION_ENV],
                channel: process.env[UI_ISOLATION_CHANNEL_ENV],
                run: process.env[UI_ISOLATION_RUN_ENV],
            }
            Reflect.deleteProperty(process.env, UI_ISOLATION_ENV)
            Reflect.deleteProperty(process.env, UI_ISOLATION_CHANNEL_ENV)
            Reflect.deleteProperty(process.env, UI_ISOLATION_RUN_ENV)
            let resolved = false

            try {
                // Act
                const launch = launchChromeGuiHost({
                    platform: "win32",
                    env: {},
                    exists: () => {
                        resolved = true
                        return false
                    },
                })

                // Assert
                await expect(launch).rejects.toThrow(/refusing to launch a host browser UI process/)
                expect(resolved).toBe(false)
            } finally {
                for (const [name, value] of [
                    [UI_ISOLATION_ENV, previous.marker],
                    [UI_ISOLATION_CHANNEL_ENV, previous.channel],
                    [UI_ISOLATION_RUN_ENV, previous.run],
                ] as const) {
                    if (value === undefined) Reflect.deleteProperty(process.env, name)
                    else process.env[name] = value
                }
            }
        },
        launchTestTimeout,
    )

    it(
        "launches with the default timeout when no override is supplied",
        async () => {
            // Arrange
            const launch = launchWithMode("cdp-host", { executable: fakeBrowser })

            // Act
            const host = await launch

            // Assert
            expect(host).toBeDefined()
            await host.close()
        },
        launchTestTimeout,
    )

    it(
        "reports unavailability before spawning when no browser executable exists",
        async () => {
            // Arrange
            const options = {
                platform: "win32" as const,
                env: {},
                exists: () => false,
                uiExecutionGuard: permitUiExecutionGuard,
            }

            // Act
            const launch = launchChromeGuiHost(options)

            // Assert
            await expect(launch).rejects.toBeInstanceOf(DesktopGuiHostUnavailableError)
        },
        launchTestTimeout,
    )

    it(
        "fails when the browser executable cannot be spawned",
        async () => {
            // Arrange
            const dir = mkdtempSync(join(tmpdir(), "oc-fleet-gui-noexec-"))
            const executable = join(dir, "browser")
            writeFileSync(executable, "#!/bin/sh\nexit 0\n")
            chmodSync(executable, 0o644)
            let launchError: unknown

            try {
                // Act
                await launchChromeGuiHost({ executable, timeoutMs: 1000, uiExecutionGuard: permitUiExecutionGuard })
            } catch (error) {
                launchError = error
            } finally {
                rmSync(dir, { recursive: true, force: true })
            }

            // Assert
            expect(launchError).toBeInstanceOf(DesktopGuiHostUnavailableError)
            expect((launchError as Error).message).toBe("browser host failed to start")
        },
        launchTestTimeout,
    )

    it(
        "fails when the browser process exits before exposing a target",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 1000 }

            // Act
            const launch = launchWithMode("exit", options)

            // Assert
            await expect(launch).rejects.toThrow("browser host exited before debugging target")
        },
        launchTestTimeout,
    )

    it(
        "includes browser stderr diagnostics when the browser host stalls",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 200 }

            // Act
            const launch = launchWithMode("stderr-silent", options)

            // Assert
            await expect(launch).rejects.toThrow("browser host did not expose a page target: browser host stalled")
        },
        launchTestTimeout,
    )

    it(
        "times out when the browser CDP socket never completes its handshake",
        async () => {
            // Arrange
            const options: ChromeHostOptions = {
                executable: fakeBrowser,
                timeoutMs: 5000,
                connectTimeoutMs: 100,
            }

            // Act
            const launch = launchWithMode("ws-hang", options)

            // Assert
            await expect(launch).rejects.toThrow("browser CDP socket timed out")
        },
        launchTestTimeout,
    )

    it(
        "fails when the debugging endpoint never responds",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 200 }

            // Act
            const launch = launchWithMode("silent", options)

            // Assert
            await expect(launch).rejects.toThrow("browser host did not expose a page target")
        },
        launchTestTimeout,
    )

    it(
        "fails when the debugging endpoint returns an error status",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 1000 }

            // Act
            const launch = launchWithMode("http-500", options)

            // Assert
            await expect(launch).rejects.toThrow("browser host did not expose a page target")
        },
        launchTestTimeout,
    )

    it(
        "fails when the debugging endpoint has no page target",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 1000 }

            // Act
            const launch = launchWithMode("empty", options)

            // Assert
            await expect(launch).rejects.toThrow("browser host did not expose a page target")
        },
        launchTestTimeout,
    )

    it(
        "fails when the browser CDP socket cannot connect",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 5000 }

            // Act
            const launch = launchWithMode("bad-ws", options)

            // Assert
            await expect(launch).rejects.toThrow("browser CDP socket failed")
        },
        launchTestTimeout,
    )

    it(
        "fails when a CDP command returns an error response",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 5000 }

            // Act
            const launch = launchWithMode("cdp-error", options)

            // Assert
            await expect(launch).rejects.toBeInstanceOf(Error)
        },
        launchTestTimeout,
    )

    it(
        "fails when a CDP command times out",
        async () => {
            // Arrange
            const options: ChromeHostOptions = {
                executable: fakeBrowser,
                timeoutMs: 2000,
                commandTimeoutMs: 100,
            }

            // Act
            const launch = launchWithMode("no-response", options)

            // Assert
            await expect(launch).rejects.toThrow("browser CDP command timed out: Runtime.enable")
        },
        launchTestTimeout,
    )

    it(
        "rejects a pending CDP command when the socket closes",
        async () => {
            // Arrange
            const options: ChromeHostOptions = { executable: fakeBrowser, timeoutMs: 5000 }

            // Act
            const launch = launchWithMode("close-on-command", options)

            // Assert
            await expect(launch).rejects.toThrow("browser CDP socket closed")
        },
        launchTestTimeout,
    )
})
