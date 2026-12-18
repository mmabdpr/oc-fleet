import { describe, expect, it } from "vitest"
import { mousePressSequence, mouseReleaseSequence, namedKeySequence } from "./harness/input.ts"
import { findTextInLines } from "./harness/screen.ts"
import { SYNC_ACK, scanSyncOutput } from "./harness/sync.ts"
import { createBoardDataPort, createBoardFetch } from "./harness/board-data.ts"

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

describe("deterministic board data port (state-based unit tests)", () => {
    it("serves board tasks and status through the owned port", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
            method: "POST",
            body: JSON.stringify({ input: { method: "list", params: {} } }),
        })
        const body = (await response.json()) as { output: { result: { id: string }[] } }

        // Assert
        expect(response.status).toBe(200)
        expect(body.output.result.map((task) => task.id)).toEqual([
            "T-0101",
            "T-0102",
            "T-0103",
            "T-0201",
            "T-0202",
            "T-0203",
        ])
    })

    it("serves status, show, loop status, stats, quota, and sync data", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)
        const call = async (method: string, params?: Record<string, unknown>) => {
            const response = await fetch("http://tui-host.test/api/rpc/oc-fleet/call", {
                method: "POST",
                body: JSON.stringify({ input: { method, params } }),
            })
            return (await response.json()) as { output: { result: unknown } }
        }

        // Act
        const [status, show, missingShow, loopStatus, stats, quota, sync] = await Promise.all([
            call("status"),
            call("show", { id: "T-0102" }),
            call("show"),
            call("loop_status"),
            call("stats"),
            call("quota"),
            call("sync_status"),
        ])

        // Assert
        expect((status.output.result as { counts: { backlog: number } }).counts.backlog).toBe(3)
        expect((show.output.result as { id: string }).id).toBe("T-0102")
        expect((missingShow.output.result as { id: string }).id).toBe("T-0101")
        expect((loopStatus.output.result as { ticks: number }).ticks).toBe(0)
        expect((stats.output.result as { total: number }).total).toBe(6)
        expect((quota.output.result as { degraded: boolean }).degraded).toBe(false)
        expect((sync.output.result as { link_count: number }).link_count).toBe(0)
    })

    it("serves every control RPC method", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)
        const call = async (method: string, init?: RequestInit) => {
            const response = await fetch(`http://tui-host.test/api/rpc/oc-fleet/${method}`, init)
            return { status: response.status, body: response.status === 200 ? await response.json() : undefined }
        }

        // Act
        const [ensure, loop, tick, pause, resume] = await Promise.all([
            call("ensure"),
            call("loop"),
            call("tick"),
            call("pause"),
            call("resume"),
        ])

        // Assert
        expect(ensure.body).toEqual({ output: { initialized: true } })
        expect(loop.body).toEqual({ output: { paused: false, ticks: 0 } })
        expect(tick.body).toEqual({ output: { started: false } })
        expect(pause.body).toEqual({ output: { paused: false } })
        expect(resume.body).toEqual({ output: {} })
    })

    it("accepts URL and Request fetch inputs", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const urlResponse = await fetch(new URL("http://tui-host.test/api/rpc/oc-fleet/ensure"))
        const requestResponse = await fetch(new Request("http://tui-host.test/api/rpc/oc-fleet/ensure"))

        // Assert
        expect(urlResponse.status).toBe(200)
        expect(requestResponse.status).toBe(200)
    })

    it("returns 404 for unknown routes and RPC methods", async () => {
        // Arrange
        const port = createBoardDataPort()
        const fetch = createBoardFetch(port)

        // Act
        const route = await fetch("http://tui-host.test/not-rpc")
        const method = await fetch("http://tui-host.test/api/rpc/oc-fleet/unknown", {
            method: "POST",
            body: JSON.stringify({ input: {} }),
        })

        // Assert
        expect(route.status).toBe(404)
        expect(method.status).toBe(404)
    })

    it("falls back to the first task when show has no id", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const result = port.call("show") as { id: string }

        // Assert
        expect(result.id).toBe("T-0101")
    })

    it("exposes the deterministic control results directly on the port", () => {
        // Arrange
        const port = createBoardDataPort()

        // Act
        const results = {
            ensure: port.ensure(),
            loop: port.loop(),
            tick: port.tick(),
            pause: port.pause(),
            resume: port.resume(),
            missing: port.call("missing"),
        }

        // Assert
        expect(results).toEqual({
            ensure: { initialized: true },
            loop: { paused: false, ticks: 0 },
            tick: { started: false },
            pause: { paused: false },
            resume: {},
            missing: undefined,
        })
    })
})
