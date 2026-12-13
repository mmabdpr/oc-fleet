import assert from "node:assert/strict"
import { existsSync, mkdtempSync, realpathSync, rmSync, statSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import test, { type TestContext } from "node:test"
import { fileURLToPath, pathToFileURL } from "node:url"
import {
    nodeClock,
    nodeEnginePorts,
    nodeEnvironment,
    nodeFilesystem,
    nodeIds,
    nodeSpawn,
    type EngineClock,
    type EngineEnvironment,
    type EngineProcess,
    type EngineSpawn,
    type EngineSpawnOptions,
    type PluginIds,
} from "../../src/ports.ts"
import { defineContractSuite, errorCode, withTimeout, type ContractCase } from "./contract-suite.ts"

// Boundary kind (R-0003): contract tests for every EngineClock, PluginIds,
// EngineEnvironment, and EngineSpawn implementation. The real Node adapters and
// the exported fakes run the same semantic cases, so a collaboration test can
// stub any of these results and point at the matching contract case.
//
// The fake spawn is a scripted EngineProcess, not a fake of the engine client:
// it exercises the port's channels, exit/error events, and kill behavior. The
// missing-executable spawn is the crash-test double for the process failure
// response. The real process cases are thin true external-boundary checks; the
// contract they prove is the same one the scripted spawn must satisfy.

// ---------------------------------------------------------------------------
// Clock
// ---------------------------------------------------------------------------

export type MemoryClock = {
    clock: EngineClock
    set(value: number): void
    advance(milliseconds: number): void
}

/** Deterministic clock fake for collaboration tests. */
export function memoryClock(start = 1_700_000_000_000): MemoryClock {
    let current = start
    return {
        clock: { now: () => current },
        set: (value) => {
            current = value
        },
        advance: (milliseconds) => {
            current += milliseconds
        },
    }
}

const clockCases: readonly ContractCase<EngineClock>[] = [
    {
        name: "now returns a finite non-negative epoch-millisecond timestamp",
        run(_t, clock) {
            // Act
            const value = clock.now()

            // Assert
            assert.equal(Number.isFinite(value), true)
            assert.ok(value >= 0)
            assert.ok(value <= Number.MAX_SAFE_INTEGER)
        },
    },
    {
        name: "now returns an integer number of epoch milliseconds",
        run(_t, clock) {
            // Act
            const value = clock.now()

            // Assert
            assert.equal(Number.isInteger(value), true)
        },
    },
]

function defineClockContracts(): void {
    defineContractSuite<EngineClock>(
        "clock",
        [
            { name: "node", create: () => nodeClock },
            { name: "memory", create: () => memoryClock().clock },
        ],
        clockCases,
    )

    test("memory clock: set and advance move the configured time", () => {
        // Arrange
        const clock = memoryClock(1_000)

        // Act
        clock.set(2_000)
        clock.advance(500)

        // Assert
        assert.equal(clock.clock.now(), 2_500)
    })
}

// ---------------------------------------------------------------------------
// Ids
// ---------------------------------------------------------------------------

/** Deterministic id fake for collaboration tests. */
export function sequentialIds(prefix = "ses_contract"): PluginIds {
    let next = 0
    return {
        uuid: () => {
            next += 1
            return `${prefix}_${next}`
        },
    }
}

const idsCases: readonly ContractCase<PluginIds>[] = [
    {
        name: "uuid returns a non-empty string",
        run(_t, ids) {
            // Act
            const value = ids.uuid()

            // Assert
            assert.equal(typeof value, "string")
            assert.ok(value.length > 0)
        },
    },
    {
        name: "uuid returns unique values across calls",
        run(_t, ids) {
            // Arrange
            const values = new Set<string>()

            // Act
            for (let index = 0; index < 100; index += 1) {
                values.add(ids.uuid())
            }

            // Assert
            assert.equal(values.size, 100)
        },
    },
]

function defineIdContracts(): void {
    defineContractSuite<PluginIds>(
        "ids",
        [
            { name: "node", create: () => nodeIds },
            { name: "sequential", create: () => sequentialIds() },
        ],
        idsCases,
    )

    test("node ids: uuid returns a version-4 identifier", () => {
        // Act
        const value = nodeIds.uuid()

        // Assert
        assert.match(value, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
    })

    test("sequential ids: uuid increments the suffix", () => {
        // Arrange
        const ids = sequentialIds("owner")

        // Act
        const first = ids.uuid()
        const second = ids.uuid()

        // Assert
        assert.equal(first, "owner_1")
        assert.equal(second, "owner_2")
    })
}

// ---------------------------------------------------------------------------
// Environment
// ---------------------------------------------------------------------------

export type MemoryEnvironmentOptions = {
    variables?: Record<string, string | undefined>
    home?: string
    moduleDirectory?: (moduleUrl: string) => string
    exists?: (path: string) => boolean
    statMtime?: (path: string) => { mtimeMs: number } | null
}

/**
 * In-memory environment fake for collaboration tests. Ambient variables are a
 * private map, so a test cannot accidentally read the runner's environment.
 * File metadata probes are injected because they are a different port.
 */
export function memoryEnvironment(options: MemoryEnvironmentOptions = {}): EngineEnvironment {
    const variables = { ...(options.variables ?? {}) }
    return {
        variable: (name) => variables[name],
        variables: (overrides) => ({ ...variables, ...overrides }),
        home: () => options.home ?? "/home/tester",
        join: (...segments) => join(...segments),
        moduleDirectory: options.moduleDirectory ?? ((moduleUrl) => dirname(fileURLToPath(moduleUrl))),
        exists: options.exists ?? (() => false),
        statMtime: options.statMtime ?? (() => null),
    }
}

export type EnvironmentContractSubject = {
    environment: EngineEnvironment
    root: string
    variableName: string
    variableValue: string
    ambientName: string
    ambientValue: string | undefined
    ambient(name: string): string | undefined
}

function nodeEnvironmentSubject(t: TestContext): EnvironmentContractSubject {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-environment-"))
    t.after(() => rmSync(root, { recursive: true, force: true }))
    const variableName = "OC_FLEET_CONTRACT_PROBE"
    const previous = process.env[variableName]
    process.env[variableName] = "probe"
    t.after(() => {
        if (previous === undefined) {
            delete process.env[variableName]
        } else {
            process.env[variableName] = previous
        }
    })
    return {
        environment: nodeEnvironment,
        root,
        variableName,
        variableValue: "probe",
        ambientName: "PATH",
        ambientValue: process.env.PATH,
        ambient: (name) => process.env[name],
    }
}

function memoryEnvironmentSubject(t: TestContext): EnvironmentContractSubject {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-environment-"))
    t.after(() => rmSync(root, { recursive: true, force: true }))
    const variables: Record<string, string | undefined> = { OC_FLEET_CONTRACT_PROBE: "probe", PATH: "/usr/bin" }
    const environment = memoryEnvironment({
        variables,
        home: root,
        exists: existsSync,
        statMtime: (path) => {
            try {
                return { mtimeMs: statSync(path).mtimeMs }
            } catch {
                return null
            }
        },
    })
    return {
        environment,
        root,
        variableName: "OC_FLEET_CONTRACT_PROBE",
        variableValue: "probe",
        ambientName: "PATH",
        ambientValue: "/usr/bin",
        ambient: (name) => variables[name],
    }
}

const environmentCases: readonly ContractCase<EnvironmentContractSubject>[] = [
    {
        name: "variable returns the configured value",
        run(_t, subject) {
            // Act
            const value = subject.environment.variable(subject.variableName)

            // Assert
            assert.equal(value, subject.variableValue)
        },
    },
    {
        name: "variable returns undefined for an unset name",
        run(_t, subject) {
            // Act
            const value = subject.environment.variable("OC_FLEET_CONTRACT_UNSET")

            // Assert
            assert.equal(value, undefined)
        },
    },
    {
        name: "variables applies overrides over the ambient values",
        run(_t, subject) {
            // Act
            const variables = subject.environment.variables({ [subject.variableName]: "override" })

            // Assert
            assert.equal(variables[subject.variableName], "override")
        },
    },
    {
        name: "variables preserves the ambient variables it does not override",
        run(_t, subject) {
            // Act
            const variables = subject.environment.variables({ [subject.variableName]: "override" })

            // Assert
            assert.equal(variables[subject.ambientName], subject.ambientValue)
        },
    },
    {
        name: "variables does not mutate the ambient environment",
        run(_t, subject) {
            // Act
            subject.environment.variables({ [subject.variableName]: "override" })

            // Assert
            assert.equal(subject.ambient(subject.variableName), subject.variableValue)
        },
    },
    {
        name: "home returns a non-empty directory",
        run(_t, subject) {
            // Act
            const home = subject.environment.home()

            // Assert
            assert.equal(typeof home, "string")
            assert.ok(home.length > 0)
        },
    },
    {
        name: "join composes path segments",
        run(_t, subject) {
            // Arrange
            const segments = ["alpha", "beta"]

            // Act
            const path = subject.environment.join(...segments)

            // Assert
            assert.equal(path, join(...segments))
        },
    },
    {
        name: "moduleDirectory resolves a module URL",
        run(_t, subject) {
            // Arrange
            const moduleUrl = pathToFileURL(join(tmpdir(), "oc-fleet-contract", "engine.ts")).href

            // Act
            const directory = subject.environment.moduleDirectory(moduleUrl)

            // Assert
            assert.equal(directory, dirname(fileURLToPath(moduleUrl)))
        },
    },
    {
        name: "exists reports a present path",
        run(_t, subject) {
            // Arrange
            const path = join(subject.root, "present.txt")
            writeFileSync(path, "content")

            // Act
            const present = subject.environment.exists(path)

            // Assert
            assert.equal(present, true)
        },
    },
    {
        name: "exists reports a missing path",
        run(_t, subject) {
            // Arrange
            const path = join(subject.root, "absent.txt")

            // Act
            const present = subject.environment.exists(path)

            // Assert
            assert.equal(present, false)
        },
    },
    {
        name: "statMtime reports file metadata",
        run(_t, subject) {
            // Arrange
            const path = join(subject.root, "present.txt")
            writeFileSync(path, "content")

            // Act
            const metadata = subject.environment.statMtime(path)

            // Assert
            assert.equal(typeof metadata?.mtimeMs, "number")
        },
    },
    {
        name: "statMtime reports a missing path as null",
        run(_t, subject) {
            // Arrange
            const path = join(subject.root, "absent.txt")

            // Act
            const metadata = subject.environment.statMtime(path)

            // Assert
            assert.equal(metadata, null)
        },
    },
]

function defineEnvironmentContracts(): void {
    defineContractSuite<EnvironmentContractSubject>(
        "environment",
        [
            { name: "node", create: nodeEnvironmentSubject },
            { name: "memory", create: memoryEnvironmentSubject },
        ],
        environmentCases,
    )
}

// ---------------------------------------------------------------------------
// Process spawn
// ---------------------------------------------------------------------------

type ProcessResult = {
    stdout: string
    code: number | null
    signal: string | null
}

function collect(child: EngineProcess): Promise<ProcessResult> {
    child.stdout.setEncoding("utf8")
    return new Promise<ProcessResult>((resolve) => {
        let stdout = ""
        child.stdout.on("data", (chunk) => {
            stdout += chunk
        })
        child.on("exit", (code, signal) => resolve({ stdout, code, signal }))
    })
}

function failure(child: EngineProcess): Promise<Error> {
    return new Promise<Error>((resolve) => {
        child.on("error", (error) => resolve(error))
    })
}

type SpawnRequest = {
    command: string
    args: readonly string[]
    options: EngineSpawnOptions
}

type SpawnContractSubject = {
    spawn: EngineSpawn
    request: SpawnRequest
}

type SpawnContractImplementation = {
    readonly name: string
    writing(stdout: string, exitCode: number): SpawnContractSubject
    echoing(): SpawnContractSubject
    environment(marker: string, cwd: string): SpawnContractSubject
    missing(): SpawnContractSubject
    longRunning(): SpawnContractSubject
}

function spawnOptions(cwd = process.cwd(), env: Record<string, string | undefined> = process.env): EngineSpawnOptions {
    return { cwd, env, stdio: ["pipe", "pipe", "pipe"] }
}

function nodeSpawnImplementation(): SpawnContractImplementation {
    return {
        name: "node",
        writing: (stdout, exitCode) => ({
            spawn: nodeSpawn,
            request: {
                command: process.execPath,
                args: ["-e", `process.stdout.write(${JSON.stringify(stdout)}); process.exit(${exitCode})`],
                options: spawnOptions(),
            },
        }),
        echoing: () => ({
            spawn: nodeSpawn,
            request: {
                command: process.execPath,
                args: ["-e", "process.stdin.once('data', (chunk) => { process.stdout.write(chunk); process.exit(0) })"],
                options: spawnOptions(),
            },
        }),
        environment: (marker, cwd) => ({
            spawn: nodeSpawn,
            request: {
                command: process.execPath,
                args: [
                    "-e",
                    `process.stdout.write(JSON.stringify({ cwd: process.cwd(), marker: process.env.${marker} }))`,
                ],
                options: spawnOptions(cwd, { ...process.env, [marker]: "forwarded" }),
            },
        }),
        missing: () => ({
            spawn: nodeSpawn,
            request: {
                command: `oc-fleet-contract-missing-${Date.now()}`,
                args: [],
                options: spawnOptions(),
            },
        }),
        longRunning: () => ({
            spawn: nodeSpawn,
            request: {
                command: process.execPath,
                args: ["-e", "setInterval(() => {}, 1000)"],
                options: spawnOptions(),
            },
        }),
    }
}

type ScriptedProcessOptions = {
    stdout?: string
    exitCode?: number | null
    exitSignal?: string | null
    stdinEcho?: boolean
    stayAlive?: boolean
    error?: Error
}

/**
 * A scripted EngineProcess for the process-port contract and collaboration
 * tests. Emission is scheduled as a microtask so a caller can attach listeners
 * after spawn returns, matching the real adapter's asynchronous events.
 */
export function scriptedProcess(options: ScriptedProcessOptions = {}): EngineProcess {
    const stdoutListeners: Array<(chunk: string) => void> = []
    const stderrListeners: Array<(chunk: string) => void> = []
    const errorListeners: Array<(error: Error) => void> = []
    const exitListeners: Array<(code: number | null, signal: string | null) => void> = []
    let killed = false
    let settled = false

    const emitStdout = (chunk: string): void => {
        for (const listener of stdoutListeners) {
            listener(chunk)
        }
    }
    const emitExit = (code: number | null, signal: string | null): void => {
        if (settled) {
            return
        }
        settled = true
        for (const listener of exitListeners) {
            listener(code, signal)
        }
    }

    function on(event: "error", listener: (error: Error) => void): void
    function on(event: "exit", listener: (code: number | null, signal: string | null) => void): void
    function on(
        event: "error" | "exit",
        listener: ((error: Error) => void) | ((code: number | null, signal: string | null) => void),
    ): void {
        if (event === "error") {
            errorListeners.push(listener as (error: Error) => void)
        } else {
            exitListeners.push(listener as (code: number | null, signal: string | null) => void)
        }
    }

    const child: EngineProcess = {
        pid: 4242,
        get killed() {
            return killed
        },
        stdin: {
            writable: true,
            write: (data, callback) => {
                if (options.stdinEcho) {
                    queueMicrotask(() => {
                        emitStdout(data)
                        emitExit(options.exitCode ?? 0, options.exitSignal ?? null)
                    })
                }
                callback?.(null)
                return true
            },
        },
        stdout: {
            setEncoding: () => undefined,
            on: (_event, listener) => {
                stdoutListeners.push(listener)
            },
        },
        stderr: {
            setEncoding: () => undefined,
            on: (_event, listener) => {
                stderrListeners.push(listener)
            },
        },
        on,
        kill: (_signal) => {
            killed = true
            queueMicrotask(() => emitExit(null, "SIGTERM"))
            return true
        },
    }

    if (!options.stayAlive && !options.stdinEcho) {
        queueMicrotask(() => {
            if (options.stdout !== undefined) {
                emitStdout(options.stdout)
            }
            if (options.error !== undefined) {
                settled = true
                for (const listener of errorListeners) {
                    listener(options.error)
                }
                return
            }
            emitExit(options.exitCode ?? 0, options.exitSignal ?? null)
        })
    }

    return child
}

type SpawnCall = {
    command: string
    args: readonly string[]
    options: EngineSpawnOptions
}

/** Scripted spawn fake: the response function decides each child's behavior. */
export function scriptedSpawn(respond: (call: SpawnCall) => ScriptedProcessOptions): {
    spawn: EngineSpawn
    calls: SpawnCall[]
} {
    const calls: SpawnCall[] = []
    return {
        calls,
        spawn: (command, args, options) => {
            const call = { command, args, options }
            calls.push(call)
            return scriptedProcess(respond(call))
        },
    }
}

function scriptedSpawnImplementation(): SpawnContractImplementation {
    const request = (): SpawnRequest => ({
        command: "engine",
        args: ["--contract"],
        options: spawnOptions("/repo", {}),
    })
    return {
        name: "scripted",
        writing: (stdout, exitCode) => ({
            spawn: scriptedSpawn(() => ({ stdout, exitCode })).spawn,
            request: request(),
        }),
        echoing: () => ({
            spawn: scriptedSpawn(() => ({ stdinEcho: true, exitCode: 0 })).spawn,
            request: request(),
        }),
        environment: (marker, cwd) => ({
            spawn: scriptedSpawn((call) => ({
                stdout: JSON.stringify({ cwd: realpathSync(call.options.cwd), marker: call.options.env[marker] }),
                exitCode: 0,
            })).spawn,
            request: {
                command: "engine",
                args: ["--contract"],
                options: spawnOptions(cwd, { ...process.env, [marker]: "forwarded" }),
            },
        }),
        missing: () => ({
            spawn: scriptedSpawn(() => ({
                error: Object.assign(new Error("spawn oc-fleet-contract-missing ENOENT"), { code: "ENOENT" }),
            })).spawn,
            request: request(),
        }),
        longRunning: () => ({
            spawn: scriptedSpawn(() => ({ stayAlive: true })).spawn,
            request: request(),
        }),
    }
}

const spawnImplementations: readonly SpawnContractImplementation[] = [
    nodeSpawnImplementation(),
    scriptedSpawnImplementation(),
]

type SpawnContractCase = {
    readonly name: string
    arrange(implementation: SpawnContractImplementation): SpawnContractSubject
    run(t: TestContext, subject: SpawnContractSubject): void | Promise<void>
}

const spawnCases: readonly SpawnContractCase[] = [
    {
        name: "delivers the child's stdout and exit code",
        arrange: (implementation) => implementation.writing("engine-ready", 0),
        async run(t, subject) {
            // Arrange
            const { spawn, request } = subject
            const child = spawn(request.command, request.args, request.options)
            t.after(() => {
                child.kill("SIGTERM")
            })

            // Act
            const result = await withTimeout(collect(child), "child exit")

            // Assert
            assert.equal(result.stdout, "engine-ready")
            assert.equal(result.code, 0)
        },
    },
    {
        name: "accepts stdin writes and delivers them to the child",
        arrange: (implementation) => implementation.echoing(),
        async run(t, subject) {
            // Arrange
            const { spawn, request } = subject
            const child = spawn(request.command, request.args, request.options)
            t.after(() => {
                child.kill("SIGTERM")
            })
            const output = collect(child)

            // Act
            const accepted = child.stdin.write("engine-ready")

            // Assert
            assert.equal(accepted, true)
            assert.equal((await withTimeout(output, "echoed stdin")).stdout, "engine-ready")
        },
    },
    {
        name: "forwards cwd and environment overrides",
        arrange: (implementation) => implementation.environment("OC_FLEET_CONTRACT_MARKER", "/repo"),
        async run(t, subject) {
            // Arrange
            const cwd = mkdtempSync(join(tmpdir(), "oc-fleet-spawn-"))
            t.after(() => rmSync(cwd, { recursive: true, force: true }))
            const { spawn, request } = subject
            const child = spawn(request.command, request.args, { ...request.options, cwd })
            t.after(() => {
                child.kill("SIGTERM")
            })

            // Act
            const result = await withTimeout(collect(child), "environment child exit")

            // Assert
            assert.deepEqual(JSON.parse(result.stdout), { cwd: realpathSync(cwd), marker: "forwarded" })
        },
    },
    {
        name: "reports a missing executable through the error event",
        arrange: (implementation) => implementation.missing(),
        async run(t, subject) {
            // Arrange
            const { spawn, request } = subject
            const child = spawn(request.command, request.args, request.options)

            // Act
            const error = await withTimeout(failure(child), "spawn error")

            // Assert
            assert.equal(errorCode(error), "ENOENT")
        },
    },
    {
        name: "kills a long-running child and reports the signal",
        arrange: (implementation) => implementation.longRunning(),
        async run(t, subject) {
            // Arrange
            const { spawn, request } = subject
            const child = spawn(request.command, request.args, request.options)
            const exit = collect(child)

            // Act
            const killed = child.kill("SIGTERM")

            // Assert
            const result = await withTimeout(exit, "killed child exit")
            assert.equal(killed, true)
            assert.equal(child.killed, true)
            assert.equal(result.signal, "SIGTERM")
        },
    },
]

function defineSpawnContracts(): void {
    for (const implementation of spawnImplementations) {
        for (const contractCase of spawnCases) {
            test(`process contract [${implementation.name}]: ${contractCase.name}`, async (t) => {
                await contractCase.run(t, contractCase.arrange(implementation))
            })
        }
    }
}

// ---------------------------------------------------------------------------
// Engine ports composition
// ---------------------------------------------------------------------------

function defineEnginePortCompositionContract(): void {
    test("engine ports contract: nodeEnginePorts wires the real adapters", () => {
        // Act
        const ports = nodeEnginePorts

        // Assert
        assert.equal(ports.spawn, nodeSpawn)
        assert.equal(ports.clock, nodeClock)
        assert.equal(ports.environment, nodeEnvironment)
        assert.equal(ports.filesystem, nodeFilesystem)
    })

    test("engine ports contract: the composed clock reports a timestamp", () => {
        // Act
        const value = nodeEnginePorts.clock.now()

        // Assert
        assert.equal(Number.isInteger(value), true)
        assert.ok(value >= 0)
    })

    test("engine ports contract: the composed environment reports a home directory", () => {
        // Act
        const home = nodeEnginePorts.environment.home()

        // Assert
        assert.equal(typeof home, "string")
        assert.ok(home.length > 0)
    })

    test("engine ports contract: the composed filesystem resolves a path", () => {
        // Arrange
        const segments = [tmpdir(), "oc-fleet-composed", "loading.jsonl"]

        // Act
        const path = nodeEnginePorts.filesystem.resolve(...segments)

        // Assert
        assert.equal(path, resolve(...segments))
    })

    test("engine ports contract: the composed spawn delivers child output", async (t) => {
        // Arrange
        const child = nodeEnginePorts.spawn(
            process.execPath,
            ["-e", "process.stdout.write('composed')"],
            spawnOptions(),
        )
        t.after(() => {
            child.kill("SIGTERM")
        })

        // Act
        const result = await withTimeout(collect(child), "composed child exit")

        // Assert
        assert.equal(result.stdout, "composed")
        assert.equal(result.code, 0)
    })
}

export function defineEnginePortContracts(): void {
    defineClockContracts()
    defineIdContracts()
    defineEnvironmentContracts()
    defineSpawnContracts()
    defineEnginePortCompositionContract()
}
