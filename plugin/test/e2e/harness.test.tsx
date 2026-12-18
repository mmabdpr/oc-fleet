import { describe, expect, it } from "vitest"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence } from "./harness/input.ts"
import { findTextInLines } from "./harness/screen.ts"
import { SYNC_ACK, scanSyncOutput } from "./harness/sync.ts"
import { createBoardDataPort, createBoardFetch, type BoardDataPort } from "./harness/board-data.ts"
import { nodePtyKillSignal, parseProcessIdentity, readProcessIdentity } from "./harness/pty.ts"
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

    it("encodes named keys as terminal escape sequences", () => {
        // Arrange
        const expected: Record<"up" | "down" | "left" | "right" | "enter" | "escape", string> = {
            up: "\x1b[A",
            down: "\x1b[B",
            left: "\x1b[D",
            right: "\x1b[C",
            enter: "\r",
            escape: "\x1b",
        }

        // Act
        const encoded = Object.fromEntries(
            Object.keys(expected).map((key) => [key, namedKeySequence(key as keyof typeof expected)]),
        )

        // Assert
        expect(encoded).toEqual(expected)
    })

    it("rejects a mouse coordinate outside the terminal cell grid", () => {
        // Arrange
        const invalid = 0

        // Act
        const encode = () => mousePressSequence(invalid, 1)

        // Assert
        expect(encode).toThrow(RangeError)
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
        const find = () => findTextInLines(lines, "")

        // Assert
        expect(find).toThrow(RangeError)
    })

    it("rejects a negative occurrence", () => {
        // Arrange
        const lines = ["row"]

        // Act
        const find = () => findTextInLines(lines, "row", -1)

        // Assert
        expect(find).toThrow(RangeError)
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
        ["darwin", "graceful", "SIGTERM"],
        ["darwin", "force", "SIGKILL"],
        ["linux", "graceful", "SIGTERM"],
        ["linux", "force", "SIGKILL"],
        ["win32", "graceful", undefined],
        ["win32", "force", undefined],
    ] as const)("maps %s %s kill to %s", (platform, mode, expected) => {
        // Arrange
        const platformName = platform
        const killMode = mode

        // Act
        const signal = nodePtyKillSignal(platformName, killMode)

        // Assert
        expect(signal).toBe(expected)
    })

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

describe("process identity token parsing (state-based unit tests)", () => {
    it("builds a stable identity token from the process start time", () => {
        // Arrange
        const psOutput = "Thu Dec 17 21:00:00 2026    \n"

        // Act
        const identity = parseProcessIdentity(4242, psOutput)

        // Assert
        expect(identity).toBe("4242:Thu Dec 17 21:00:00 2026")
    })

    it("returns undefined when the process start time output is blank", () => {
        // Arrange
        const psOutput = "   \n"

        // Act
        const identity = parseProcessIdentity(4242, psOutput)

        // Assert
        expect(identity).toBeUndefined()
    })
})

describe("process identity adapter (contract tests)", () => {
    it("reads an identity token for the current process on POSIX", () => {
        // Arrange
        const pid = process.pid

        // Act
        const identity = readProcessIdentity(pid)

        // Assert
        if (process.platform === "win32") {
            expect(identity).toBeUndefined()
        } else {
            expect(identity).toMatch(new RegExp(`^${pid}:`))
        }
    })

    it("returns undefined for a process that does not exist", () => {
        // Arrange
        const missingPid = Number.MAX_SAFE_INTEGER

        // Act
        const identity = readProcessIdentity(missingPid)

        // Assert
        expect(identity).toBeUndefined()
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
        select: (result) => (result as { id: string }[]).map((task) => task.id),
        expected: ["T-0101", "T-0102", "T-0103", "T-0201", "T-0202", "T-0203"],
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

type ControlCase = {
    readonly method: string
    readonly expected: Record<string, unknown>
}

const controlCases: readonly ControlCase[] = [
    { method: "ensure", expected: { initialized: true } },
    { method: "loop", expected: { paused: false, ticks: 0 } },
    { method: "tick", expected: { started: false } },
    { method: "pause", expected: { paused: false } },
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

describe("deterministic board data port (state-based unit tests)", () => {
    it.each(queryCases)(
        "serves the $name RPC query through the fetch adapter",
        async ({ method, params, select, expected }) => {
            // Arrange
            const port = createBoardDataPort()
            const fetch = createBoardFetch(port)

            // Act
            const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
                method: "POST",
                body: JSON.stringify({ input: { method, params } }),
            })
            const body = (await response.json()) as { output: { result: unknown } }

            // Assert
            expect({ status: response.status, result: select(body.output.result) }).toEqual({
                status: 200,
                result: expected,
            })
        },
    )

    it.each(controlCases)("serves the $method RPC control method", async ({ method, expected }) => {
        // Arrange
        const port = createBoardDataPort()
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
    })

    it("accepts a URL fetch input", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch(new URL("http://tui-host.test/api/rpc/oc-fleet/ensure"))

        // Assert
        expect({ status: response.status, body: await response.json() }).toEqual({
            status: 200,
            body: { output: { initialized: true } },
        })
    })

    it("accepts a Request fetch input", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch(new Request("http://tui-host.test/api/rpc/oc-fleet/ensure"))

        // Assert
        expect(response.status).toBe(200)
    })

    it("returns 404 for a path outside the RPC prefix", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/not-rpc")

        // Assert
        expect(response.status).toBe(404)
    })

    it("returns 404 for an unknown RPC method", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/unknown", {
            method: "POST",
            body: JSON.stringify({ input: {} }),
        })

        // Assert
        expect(response.status).toBe(404)
    })

    it.each(portCases)("exposes the $name result directly on the port", ({ invoke, expected }) => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = invoke(port)

        // Assert
        expect(result).toEqual(expected)
    })
})
