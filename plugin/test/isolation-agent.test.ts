import assert from "node:assert/strict"
import { spawn } from "node:child_process"
import {
    mkdirSync,
    mkdtempSync,
    readFileSync,
    realpathSync,
    rmSync,
    statSync,
    symlinkSync,
    writeFileSync,
} from "node:fs"
import { createServer, connect, type Server } from "node:net"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath, pathToFileURL } from "node:url"
import { parseAgentArgs, startAttestationAgent, agentMain } from "./e2e/harness/isolation-agent.ts"
import { isDirectInvocation } from "./e2e/harness/isolation-cli.ts"
import { probeIsolationChannel, probeMain } from "./e2e/harness/isolation-probe.ts"

// Boundary kinds (R-0003): state-based unit tests for the agent argument
// parser, the agent server wiring, and the probe client; collaboration tests
// for the signal wiring; and true external-boundary integration tests for the
// executables at the operating-system process and Unix-socket boundary.

const agentProgram = fileURLToPath(new URL("./e2e/harness/isolation-agent.ts", import.meta.url))

function listen(server: Server): Promise<void> {
    return new Promise((resolve) => server.once("listening", resolve))
}

function agentDirectory(): string {
    return mkdtempSync(join(tmpdir(), "oc-fleet-agent-"))
}

function options(directory: string): {
    socketPath: string
    run: string
    repo: string
    readyPath: string
    leaseSeconds: number
} {
    return {
        socketPath: join(directory, "attest.sock"),
        run: "run-1",
        repo: "/guest/run-1/repo",
        readyPath: join(directory, "ready"),
        leaseSeconds: 60,
    }
}

function query(socketPath: string, text: string): Promise<string> {
    return new Promise((resolve, reject) => {
        const socket = connect(socketPath)
        let buffer = ""
        socket.setEncoding("utf8")
        socket.on("connect", () => socket.write(text))
        socket.on("data", (chunk: string) => {
            buffer += chunk
            if (buffer.includes("\n")) {
                socket.destroy()
                resolve(buffer.slice(0, buffer.indexOf("\n")))
            }
        })
        socket.on("error", reject)
    })
}

function queryClosed(socketPath: string, text: string): Promise<void> {
    return new Promise((resolve, reject) => {
        const socket = connect(socketPath)
        socket.setEncoding("utf8")
        socket.on("connect", () => socket.write(text))
        socket.on("data", () => reject(new Error("lease-expired agent answered a nonce")))
        socket.on("close", () => resolve())
        socket.on("error", reject)
    })
}

test("the agent parser accepts the documented absolute settings", () => {
    // Arrange
    const argv = [
        "--socket",
        "/run/s",
        "--run",
        "run-1",
        "--repo",
        "/repo",
        "--ready",
        "/run/ready",
        "--lease-seconds",
        "60",
    ]

    // Act
    const parsed = parseAgentArgs(argv)

    // Assert
    assert.deepEqual(parsed, {
        socketPath: "/run/s",
        run: "run-1",
        repo: "/repo",
        readyPath: "/run/ready",
        leaseSeconds: 60,
    })
})

test("the agent parser rejects a trailing flag without a value", () => {
    // Act
    const parse = () => parseAgentArgs(["--socket"])

    // Assert
    assert.throws(parse, /--name value pairs/)
})

test("the agent parser rejects a flag that is not name-prefixed", () => {
    // Act
    const parse = () => parseAgentArgs(["socket", "/run/s"])

    // Assert
    assert.throws(parse, /--name value pairs/)
})

test("the agent parser requires a socket", () => {
    // Act
    const parse = () => parseAgentArgs(["--run", "run-1", "--repo", "/repo", "--ready", "/ready"])

    // Assert
    assert.throws(parse, /requires --socket/)
})

test("the agent parser requires a run", () => {
    // Act
    const parse = () => parseAgentArgs(["--socket", "/run/s", "--repo", "/repo", "--ready", "/ready"])

    // Assert
    assert.throws(parse, /requires --run/)
})

test("the agent parser requires a repository", () => {
    // Act
    const parse = () => parseAgentArgs(["--socket", "/run/s", "--run", "run-1", "--ready", "/ready"])

    // Assert
    assert.throws(parse, /requires --repo/)
})

test("the agent parser requires a ready file", () => {
    // Act
    const parse = () => parseAgentArgs(["--socket", "/run/s", "--run", "run-1", "--repo", "/repo"])

    // Assert
    assert.throws(parse, /requires --ready/)
})

test("the agent parser requires a bounded lease", () => {
    // Act
    const parse = () => parseAgentArgs(["--socket", "/run/s", "--run", "run-1", "--repo", "/repo", "--ready", "/ready"])

    // Assert
    assert.throws(parse, /requires --lease-seconds/)
})

test("the agent parser rejects a non-positive or non-integer lease", () => {
    // Act
    const parse = () =>
        parseAgentArgs([
            "--socket",
            "/run/s",
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            "/ready",
            "--lease-seconds",
            "0",
        ])

    // Assert
    assert.throws(parse, /bounded positive integer/)
})

test("the agent parser rejects an unbounded lease", () => {
    // Act
    const parse = () =>
        parseAgentArgs([
            "--socket",
            "/run/s",
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            "/ready",
            "--lease-seconds",
            "999999999999999999999",
        ])

    // Assert
    assert.throws(parse, /bounded positive integer/)
})

test("the agent parser rejects a relative socket", () => {
    // Act
    const parse = () =>
        parseAgentArgs([
            "--socket",
            "s",
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            "/ready",
            "--lease-seconds",
            "60",
        ])

    // Assert
    assert.throws(parse, /socket path must be absolute/)
})

test("the agent parser rejects a relative repository", () => {
    // Act
    const parse = () =>
        parseAgentArgs([
            "--socket",
            "/run/s",
            "--run",
            "run-1",
            "--repo",
            "repo",
            "--ready",
            "/ready",
            "--lease-seconds",
            "60",
        ])

    // Assert
    assert.throws(parse, /repo path must be absolute/)
})

test("the agent parser rejects a relative ready file", () => {
    // Act
    const parse = () =>
        parseAgentArgs([
            "--socket",
            "/run/s",
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            "ready",
            "--lease-seconds",
            "60",
        ])

    // Assert
    assert.throws(parse, /ready path must be absolute/)
})

test("the agent writes its ready file and answers a nonce", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const server = startAttestationAgent(settings)

    try {
        await listen(server)

        // Act
        const answer = await query(settings.socketPath, "nonce-1\n")

        // Assert
        assert.deepEqual(JSON.parse(answer), { run: "run-1", repo: "/guest/run-1/repo", nonce: "nonce-1" })
        assert.equal(readFileSync(settings.readyPath, "utf8"), "ready\n")
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent refuses requests after its bounded run lease expires", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    let now = 1_000
    const server = startAttestationAgent(settings, () => now)
    await listen(server)
    now = 1_000 + settings.leaseSeconds * 1000

    try {
        // Act
        const closed = queryClosed(settings.socketPath, "late-nonce\n")

        // Assert
        await closed
        assert.equal(server.listening, false)
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent makes the root-owned socket connectable by the test user", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const server = startAttestationAgent(settings)

    try {
        await listen(server)

        // Act
        const mode = statSync(settings.socketPath).mode & 0o777

        // Assert
        assert.equal(mode, 0o666)
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent replaces stale socket and ready files and answers multiple buffered nonces", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    writeFileSync(settings.socketPath, "stale")
    writeFileSync(settings.readyPath, "stale")
    const server = startAttestationAgent(settings)

    try {
        await listen(server)

        // Act
        const answer = await query(settings.socketPath, "first\nsecond\n")

        // Assert
        assert.deepEqual(JSON.parse(answer), { run: "run-1", repo: "/guest/run-1/repo", nonce: "first" })
        assert.equal(readFileSync(settings.readyPath, "utf8"), "ready\n")
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent holds a partial nonce until its newline arrives", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const server = startAttestationAgent(settings)
    const socket = connect(settings.socketPath)
    let buffer = ""

    try {
        await listen(server)
        await new Promise<void>((resolve) => socket.once("connect", resolve))
        socket.setEncoding("utf8")

        // Act
        socket.write("par")
        await new Promise((resolve) => setTimeout(resolve, 20))
        const answer = new Promise<string>((resolve) => {
            socket.on("data", (chunk: string) => {
                buffer += chunk
                if (buffer.includes("\n")) resolve(buffer.trim())
            })
            socket.write("tial\n")
        })

        // Assert
        assert.deepEqual(JSON.parse(await answer), {
            run: "run-1",
            repo: "/guest/run-1/repo",
            nonce: "partial",
        })
    } finally {
        socket.destroy()
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent registers a SIGTERM shutdown that closes its server", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const handlers: Array<() => void> = []
    const runtime = {
        on(_signal: "SIGTERM" | "SIGINT", handler: () => void) {
            handlers.push(handler)
        },
    }
    const server = agentMain(
        [
            "--socket",
            settings.socketPath,
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            settings.readyPath,
            "--lease-seconds",
            "60",
        ],
        runtime,
    )
    await listen(server)

    // Act
    handlers[0]()

    // Assert
    assert.equal(server.listening, false)
    rmSync(directory, { recursive: true, force: true })
})

test("the agent registers a SIGINT shutdown that closes its server", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const handlers: Array<() => void> = []
    const runtime = {
        on(_signal: "SIGTERM" | "SIGINT", handler: () => void) {
            handlers.push(handler)
        },
    }
    const server = agentMain(
        [
            "--socket",
            settings.socketPath,
            "--run",
            "run-1",
            "--repo",
            "/repo",
            "--ready",
            settings.readyPath,
            "--lease-seconds",
            "60",
        ],
        runtime,
    )
    await listen(server)

    // Act
    handlers[1]()

    // Assert
    assert.equal(server.listening, false)
    rmSync(directory, { recursive: true, force: true })
})

test("the direct-invocation check rejects an undefined entry point", () => {
    // Act
    const direct = isDirectInvocation("file:///module.ts", undefined)

    // Assert
    assert.equal(direct, false)
})

test("the direct-invocation check accepts the invoked module", () => {
    // Arrange
    const directory = agentDirectory()
    const program = join(directory, "entry.ts")
    writeFileSync(program, "")
    const moduleUrl = pathToFileURL(realpathSync(program)).href

    try {
        // Act
        const direct = isDirectInvocation(moduleUrl, program)

        // Assert
        assert.equal(direct, true)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the direct-invocation check accepts an invocation through a symlinked parent", () => {
    // Arrange
    const directory = agentDirectory()
    const real = join(directory, "real")
    mkdirSync(real)
    const program = join(real, "entry.ts")
    writeFileSync(program, "")
    const alias = join(directory, "alias")
    symlinkSync(real, alias)
    const moduleUrl = pathToFileURL(realpathSync(program)).href

    try {
        // Act
        const direct = isDirectInvocation(moduleUrl, join(alias, "entry.ts"))

        // Assert
        assert.equal(direct, true)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the direct-invocation check rejects another module", () => {
    // Arrange
    const directory = agentDirectory()
    const program = join(directory, "entry.ts")
    const other = join(directory, "other.ts")
    writeFileSync(program, "")
    writeFileSync(other, "")
    const moduleUrl = pathToFileURL(realpathSync(program)).href

    try {
        // Act
        const direct = isDirectInvocation(moduleUrl, other)

        // Assert
        assert.equal(direct, false)
    } finally {
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the direct-invocation check rejects a missing entry point", () => {
    // Act
    const direct = isDirectInvocation("file:///module.ts", "/missing/oc-fleet-module.ts")

    // Assert
    assert.equal(direct, false)
})

test("the agent executable starts, attests, and exits cleanly on SIGTERM", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const child = spawn(
        process.execPath,
        [
            "--experimental-strip-types",
            agentProgram,
            "--socket",
            settings.socketPath,
            "--run",
            "run-1",
            "--repo",
            "/guest/run-1/repo",
            "--ready",
            settings.readyPath,
            "--lease-seconds",
            "60",
        ],
        { stdio: "ignore" },
    )
    const exited = new Promise<number | null>((resolve) => child.once("exit", resolve))

    try {
        await new Promise<void>((resolve, reject) => {
            child.once("error", reject)
            const timer = setInterval(() => {
                try {
                    if (readFileSync(settings.readyPath, "utf8") === "ready\n") {
                        clearInterval(timer)
                        resolve()
                    }
                } catch {
                    // Not ready yet.
                }
            }, 20)
        })

        // Act
        child.kill("SIGTERM")
        const code = await exited

        // Assert
        assert.equal(code, 0)
    } finally {
        child.kill("SIGKILL")
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the agent executable reports invalid arguments", async () => {
    // Arrange
    const child = spawn(process.execPath, ["--experimental-strip-types", agentProgram], {
        stdio: ["ignore", "ignore", "pipe"],
    })
    let stderr = ""
    child.stderr.setEncoding("utf8")
    child.stderr.on("data", (chunk: string) => {
        stderr += chunk
    })

    // Act
    const code = await new Promise<number | null>((resolve) => child.once("exit", resolve))

    // Assert
    assert.equal(code, 1)
    assert.match(stderr, /isolation agent: Error/)
})

test("the probe resolves the channel answer for a live server", async () => {
    // Arrange
    const directory = agentDirectory()
    const socketPath = join(directory, "probe.sock")
    const server = createServer((socket) => {
        socket.on("data", (chunk: Buffer) => {
            socket.write(`answer:${chunk.toString().trim()}\n`)
        })
    })
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))

    try {
        // Act
        const answer = await probeIsolationChannel(socketPath, "nonce-1")

        // Assert
        assert.equal(answer, "answer:nonce-1")
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the probe waits for a response split across chunks", async () => {
    // Arrange
    const directory = agentDirectory()
    const socketPath = join(directory, "probe.sock")
    const server = createServer((socket) => {
        socket.on("data", () => {
            socket.write('{"run":')
            setTimeout(() => socket.write('"run-1","repo":"/repo","nonce":"nonce-1"}\n'), 10)
        })
    })
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))

    try {
        // Act
        const answer = await probeIsolationChannel(socketPath, "nonce-1")

        // Assert
        assert.deepEqual(JSON.parse(answer), { run: "run-1", repo: "/repo", nonce: "nonce-1" })
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the probe times out when the channel does not answer", async () => {
    // Arrange
    const directory = agentDirectory()
    const socketPath = join(directory, "probe.sock")
    const server = createServer()
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))

    try {
        // Act
        const probe = probeIsolationChannel(socketPath, "nonce-1", 50)

        // Assert
        await assert.rejects(probe, /did not answer within 50 ms/)
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the probe reports a connection error", async () => {
    // Act
    const probe = probeIsolationChannel("/nonexistent/oc-fleet-probe.sock", "nonce-1")

    // Assert
    await assert.rejects(probe)
})

test("the probe reports a channel that closes before answering", async () => {
    // Arrange
    const directory = agentDirectory()
    const socketPath = join(directory, "probe.sock")
    const server = createServer((socket) => socket.end())
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))

    try {
        // Act
        const probe = probeIsolationChannel(socketPath, "nonce-1", 500)

        // Assert
        await assert.rejects(probe, /closed before answering/)
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the probe CLI writes the channel answer", async () => {
    // Arrange
    const directory = agentDirectory()
    const socketPath = join(directory, "probe.sock")
    const server = createServer((socket) => {
        socket.on("data", (chunk: Buffer) => socket.write(`answer:${chunk.toString().trim()}\n`))
    })
    await new Promise<void>((resolve) => server.listen(socketPath, resolve))
    const written: string[] = []

    try {
        // Act
        await probeMain([socketPath, "nonce-1"], (text) => written.push(text))

        // Assert
        assert.deepEqual(written, ["answer:nonce-1"])
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})

test("the probe CLI requires a socket and nonce", async () => {
    // Act
    const probe = probeMain([], () => undefined)

    // Assert
    await assert.rejects(probe, /usage: isolation-probe/)
})

test("the probe executable reports invalid arguments", async () => {
    // Arrange
    const probeProgram = fileURLToPath(new URL("./e2e/harness/isolation-probe.ts", import.meta.url))
    const child = spawn(process.execPath, ["--experimental-strip-types", probeProgram], {
        stdio: ["ignore", "ignore", "pipe"],
    })
    let stderr = ""
    child.stderr.setEncoding("utf8")
    child.stderr.on("data", (chunk: string) => {
        stderr += chunk
    })

    // Act
    const code = await new Promise<number | null>((resolve) => child.once("exit", resolve))

    // Assert
    assert.equal(code, 1)
    assert.match(stderr, /isolation probe: Error/)
})

test("the probe executable prints a live answer", async () => {
    // Arrange
    const directory = agentDirectory()
    const settings = options(directory)
    const server = startAttestationAgent(settings)
    const probeProgram = fileURLToPath(new URL("./e2e/harness/isolation-probe.ts", import.meta.url))
    await listen(server)

    try {
        // Act
        const output = await new Promise<string>((resolve, reject) => {
            const child = spawn(
                process.execPath,
                ["--experimental-strip-types", probeProgram, settings.socketPath, "nonce-1"],
                { stdio: ["ignore", "pipe", "pipe"] },
            )
            let stdout = ""
            child.stdout.setEncoding("utf8")
            child.stdout.on("data", (chunk: string) => {
                stdout += chunk
            })
            child.once("error", reject)
            child.once("exit", () => resolve(stdout))
        })

        // Assert
        assert.deepEqual(JSON.parse(output), { run: "run-1", repo: "/guest/run-1/repo", nonce: "nonce-1" })
    } finally {
        server.close()
        rmSync(directory, { recursive: true, force: true })
    }
})
