import assert from "node:assert/strict"
import { mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join } from "node:path"
import test from "node:test"
import { fileURLToPath, pathToFileURL } from "node:url"
import { nodeClock, nodeEnvironment, nodeSpawn, type EngineProcess } from "../../src/ports.ts"

type ProcessResult = {
    stdout: string
    code: number | null
}

function spawnOptions() {
    return {
        cwd: nodeEnvironment.home(),
        env: nodeEnvironment.variables({}),
        stdio: ["pipe", "pipe", "pipe"] as ["pipe", "pipe", "pipe"],
    }
}

function collect(child: EngineProcess): Promise<ProcessResult> {
    child.stdout.setEncoding("utf8")
    return new Promise<ProcessResult>((resolve) => {
        let stdout = ""
        child.stdout.on("data", (chunk) => {
            stdout += chunk
        })
        child.on("exit", (code) => resolve({ stdout, code }))
    })
}

// Boundary kinds (R-0003): contract tests for the real clock and environment
// adapters, and thin true external-boundary integration tests for the real
// process adapter. Each expectation is one engine clients rely on.

export function defineEnginePortContracts(): void {
    test("clock contract: now returns a finite epoch-millisecond timestamp", () => {
        // Arrange
        const before = Date.now()

        // Act
        const value = nodeClock.now()

        // Assert
        assert.equal(Number.isFinite(value), true)
        assert.ok(value >= before)
    })

    test("environment contract: variable reads the ambient value", (t) => {
        // Arrange
        const name = "OC_FLEET_CONTRACT_PROBE"
        const previous = process.env[name]
        process.env[name] = "probe"
        t.after(() => {
            if (previous === undefined) {
                delete process.env[name]
            } else {
                process.env[name] = previous
            }
        })

        // Act
        const value = nodeEnvironment.variable(name)

        // Assert
        assert.equal(value, "probe")
    })

    test("environment contract: variables applies overrides without mutating the ambient environment", () => {
        // Arrange
        const name = "OC_FLEET_CONTRACT_OVERRIDE"
        const previous = process.env[name]

        // Act
        const variables = nodeEnvironment.variables({ [name]: "override" })

        // Assert
        assert.equal(variables[name], "override")
        assert.equal(process.env[name], previous)
    })

    test("environment contract: home returns a non-empty directory", () => {
        // Act
        const home = nodeEnvironment.home()

        // Assert
        assert.equal(home.length > 0, true)
    })

    test("environment contract: join composes path segments", () => {
        // Arrange
        const segments = ["alpha", "beta"]

        // Act
        const joined = nodeEnvironment.join(...segments)

        // Assert
        assert.equal(joined, join(...segments))
    })

    test("environment contract: moduleDirectory resolves a module URL", () => {
        // Arrange
        const moduleUrl = pathToFileURL(join(tmpdir(), "oc-fleet-contract", "engine.ts")).href

        // Act
        const directory = nodeEnvironment.moduleDirectory(moduleUrl)

        // Assert
        assert.equal(directory, dirname(fileURLToPath(moduleUrl)))
    })

    test("environment contract: exists reports a present path", (t) => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-contract-"))
        t.after(() => rmSync(directory, { recursive: true, force: true }))
        const present = join(directory, "present.txt")
        writeFileSync(present, "content")

        // Act
        const exposed = nodeEnvironment.exists(present)

        // Assert
        assert.equal(exposed, true)
    })

    test("environment contract: exists reports a missing path", (t) => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-contract-"))
        t.after(() => rmSync(directory, { recursive: true, force: true }))
        const absent = join(directory, "absent.txt")

        // Act
        const exposed = nodeEnvironment.exists(absent)

        // Assert
        assert.equal(exposed, false)
    })

    test("environment contract: statMtime reports file metadata", (t) => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-contract-"))
        t.after(() => rmSync(directory, { recursive: true, force: true }))
        const present = join(directory, "present.txt")
        writeFileSync(present, "content")

        // Act
        const metadata = nodeEnvironment.statMtime(present)

        // Assert
        assert.equal(typeof metadata?.mtimeMs, "number")
    })

    test("environment contract: statMtime reports a missing path", (t) => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-contract-"))
        t.after(() => rmSync(directory, { recursive: true, force: true }))
        const absent = join(directory, "absent.txt")

        // Act
        const metadata = nodeEnvironment.statMtime(absent)

        // Assert
        assert.equal(metadata, null)
    })

    test("process contract: spawn streams stdout and reports the exit code", async (t) => {
        // Arrange
        const script = "process.stdout.write('engine-ready')"

        // Act
        const child = nodeSpawn(process.execPath, ["-e", script], spawnOptions())
        t.after(() => {
            child.kill("SIGTERM")
        })

        // Assert
        const result = await collect(child)
        assert.equal(result.stdout, "engine-ready")
        assert.equal(result.code, 0)
    })

    test("process contract: spawn forwards cwd and environment overrides", async (t) => {
        // Arrange
        const directory = mkdtempSync(join(tmpdir(), "oc-fleet-contract-"))
        t.after(() => rmSync(directory, { recursive: true, force: true }))
        const marker = "OC_FLEET_CONTRACT_MARKER"
        const script = `process.stdout.write(JSON.stringify({ cwd: process.cwd(), marker: process.env.${marker} }))`

        // Act
        const child = nodeSpawn(process.execPath, ["-e", script], {
            cwd: directory,
            env: nodeEnvironment.variables({ [marker]: "forwarded" }),
            stdio: ["pipe", "pipe", "pipe"],
        })
        t.after(() => {
            child.kill("SIGTERM")
        })

        // Assert
        const result = await collect(child)
        assert.deepEqual(JSON.parse(result.stdout), {
            cwd: realpathSync(directory),
            marker: "forwarded",
        })
        assert.equal(result.code, 0)
    })

    test("process contract: spawn forwards stdin to the child", async (t) => {
        // Arrange
        const script = "process.stdin.once('data', (chunk) => { process.stdout.write(chunk); process.exit(0) })"
        const child = nodeSpawn(process.execPath, ["-e", script], spawnOptions())
        t.after(() => {
            child.kill("SIGTERM")
        })
        const output = collect(child)

        // Act
        const accepted = child.stdin.write("engine-ready")

        // Assert
        assert.equal(accepted, true)
        assert.equal((await output).stdout, "engine-ready")
    })
}
