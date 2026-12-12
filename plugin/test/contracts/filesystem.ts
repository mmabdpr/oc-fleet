import assert from "node:assert/strict"
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import test, { type TestContext } from "node:test"
import { pathToFileURL } from "node:url"
import { nodeFilesystem, type PluginFilesystem } from "../../src/ports.ts"

// Boundary kind (R-0003): contract tests for the real filesystem adapter plus
// an in-memory fake for state-based unit and collaboration tests. Each contract
// expectation is one filesystem behavior the loading log, version lookup, and
// file-backed maintenance lease rely on.

function temporaryDirectory(t: TestContext): string {
    const directory = mkdtempSync(join(tmpdir(), "oc-fleet-filesystem-"))
    t.after(() => rmSync(directory, { recursive: true, force: true }))
    return directory
}

export function defineFilesystemContracts(): void {
    test("filesystem contract: resolve composes an absolute path", (t) => {
        // Arrange
        const directory = temporaryDirectory(t)

        // Act
        const path = nodeFilesystem.resolve(directory, ".fleet/logs/loading.jsonl")

        // Assert
        assert.equal(path, resolve(directory, ".fleet/logs/loading.jsonl"))
    })

    test("filesystem contract: dirname returns the parent directory", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), ".fleet/logs/loading.jsonl")

        // Act
        const parent = nodeFilesystem.dirname(path)

        // Assert
        assert.equal(parent, dirname(path))
    })

    test("filesystem contract: mkdir creates nested directories", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), ".fleet/logs")

        // Act
        nodeFilesystem.mkdir(path)

        // Assert
        assert.equal(existsSync(path), true)
    })

    test("filesystem contract: mkdir accepts an existing directory", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), ".fleet/logs")
        nodeFilesystem.mkdir(path)

        // Act
        const attempt = () => nodeFilesystem.mkdir(path)

        // Assert
        assert.doesNotThrow(attempt)
    })

    test("filesystem contract: append creates a missing file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "loading.jsonl")

        // Act
        nodeFilesystem.append(path, "first\n")

        // Assert
        assert.equal(readFileSync(path, "utf8"), "first\n")
    })

    test("filesystem contract: append adds to an existing file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "loading.jsonl")
        writeFileSync(path, "first\n")

        // Act
        nodeFilesystem.append(path, "second\n")

        // Assert
        assert.equal(readFileSync(path, "utf8"), "first\nsecond\n")
    })

    test("filesystem contract: exists reports a present path", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "present.txt")
        writeFileSync(path, "content")

        // Act
        const present = nodeFilesystem.exists(path)

        // Assert
        assert.equal(present, true)
    })

    test("filesystem contract: exists reports a missing path", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "absent.txt")

        // Act
        const present = nodeFilesystem.exists(path)

        // Assert
        assert.equal(present, false)
    })

    test("filesystem contract: stat reports the byte size", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "loading.jsonl")
        writeFileSync(path, "hello")

        // Act
        const metadata = nodeFilesystem.stat(path)

        // Assert
        assert.equal(metadata.size, statSync(path).size)
        assert.equal(metadata.size, 5)
    })

    test("filesystem contract: read returns UTF-8 text from a path", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "package.json")
        writeFileSync(path, '{"version":"1.2.3"}')

        // Act
        const content = nodeFilesystem.read(path)

        // Assert
        assert.equal(content, '{"version":"1.2.3"}')
    })

    test("filesystem contract: read accepts a file URL", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "package.json")
        writeFileSync(path, '{"version":"1.2.3"}')

        // Act
        const content = nodeFilesystem.read(pathToFileURL(path))

        // Assert
        assert.equal(content, '{"version":"1.2.3"}')
    })

    test("filesystem contract: rename moves the file", (t) => {
        // Arrange
        const directory = temporaryDirectory(t)
        const source = join(directory, "loading.jsonl")
        const target = join(directory, "loading.jsonl.1")
        writeFileSync(source, "content")

        // Act
        nodeFilesystem.rename(source, target)

        // Assert
        assert.equal(existsSync(source), false)
        assert.equal(readFileSync(target, "utf8"), "content")
    })

    test("filesystem contract: join composes a relative path", () => {
        // Arrange
        const segments = [".fleet", "loop", "maintenance.lock"]

        // Act
        const path = nodeFilesystem.join(...segments)

        // Assert
        assert.equal(path, join(...segments))
    })

    test("filesystem contract: stat reports the modification time", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "maintenance.lock")
        writeFileSync(path, "owner")

        // Act
        const metadata = nodeFilesystem.stat(path)

        // Assert
        assert.equal(metadata.mtimeMs, statSync(path).mtimeMs)
    })

    test("filesystem contract: stat reports a missing path", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "missing.lock")

        // Act
        const attempt = () => nodeFilesystem.stat(path)

        // Assert
        assert.throws(attempt, (error: NodeJS.ErrnoException) => error.code === "ENOENT")
    })

    test("filesystem contract: writeNew creates a file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "maintenance.lock")

        // Act
        nodeFilesystem.writeNew(path, '{"owner":"a"}')

        // Assert
        assert.equal(readFileSync(path, "utf8"), '{"owner":"a"}')
    })

    test("filesystem contract: writeNew refuses to overwrite an existing file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "maintenance.lock")
        writeFileSync(path, "holder")

        // Act
        const attempt = () => nodeFilesystem.writeNew(path, "challenger")

        // Assert
        assert.throws(attempt, (error: NodeJS.ErrnoException) => error.code === "EEXIST")
        assert.equal(readFileSync(path, "utf8"), "holder")
    })

    test("filesystem contract: link shares the source content", (t) => {
        // Arrange
        const directory = temporaryDirectory(t)
        const source = join(directory, "maintenance.lock")
        const target = join(directory, "maintenance.lock.release")
        writeFileSync(source, "owner")

        // Act
        nodeFilesystem.link(source, target)

        // Assert
        assert.equal(readFileSync(target, "utf8"), "owner")
        assert.equal(statSync(source).ino, statSync(target).ino)
    })

    test("filesystem contract: link refuses an existing target", (t) => {
        // Arrange
        const directory = temporaryDirectory(t)
        const source = join(directory, "maintenance.lock")
        const target = join(directory, "maintenance.lock.release")
        writeFileSync(source, "owner")
        writeFileSync(target, "holder")

        // Act
        const attempt = () => nodeFilesystem.link(source, target)

        // Assert
        assert.throws(attempt, (error: NodeJS.ErrnoException) => error.code === "EEXIST")
        assert.equal(readFileSync(target, "utf8"), "holder")
    })

    test("filesystem contract: unlink removes the file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "maintenance.lock.release")
        writeFileSync(path, "owner")

        // Act
        nodeFilesystem.unlink(path)

        // Assert
        assert.equal(existsSync(path), false)
    })

    test("filesystem contract: unlink reports a missing file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "maintenance.lock.release")

        // Act
        const attempt = () => nodeFilesystem.unlink(path)

        // Assert
        assert.throws(attempt, (error: NodeJS.ErrnoException) => error.code === "ENOENT")
    })

    test("filesystem contract: remove deletes the file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "loading.jsonl.1")
        writeFileSync(path, "content")

        // Act
        nodeFilesystem.remove(path)

        // Assert
        assert.equal(existsSync(path), false)
    })

    test("filesystem contract: remove ignores a missing file", (t) => {
        // Arrange
        const path = join(temporaryDirectory(t), "loading.jsonl.1")

        // Act
        nodeFilesystem.remove(path)

        // Assert
        assert.equal(existsSync(path), false)
    })

    test("memory filesystem: stat defaults to a realistic modification time", () => {
        // Arrange
        const memory = memoryFilesystem({ files: { "/repo/loading.jsonl": "content" } })

        // Act
        const metadata = memory.filesystem.stat("/repo/loading.jsonl")

        // Assert
        assert.ok(metadata.mtimeMs >= Date.UTC(2020, 0, 1))
        assert.ok(metadata.mtimeMs <= Date.UTC(2030, 0, 1))
    })

    test("memory filesystem: stat reports the configured modification time", () => {
        // Arrange
        const mtimeMs = 1_650_000_000_123
        const memory = memoryFilesystem({ files: { "/repo/loading.jsonl": "content" }, mtimeMs })

        // Act
        const metadata = memory.filesystem.stat("/repo/loading.jsonl")

        // Assert
        assert.equal(metadata.mtimeMs, mtimeMs)
    })

    test("memory filesystem: stat reports a missing path as ENOENT", () => {
        // Arrange
        const memory = memoryFilesystem()

        // Act
        const attempt = () => memory.filesystem.stat("/repo/missing.lock")

        // Assert
        assert.throws(attempt, (error: NodeJS.ErrnoException) => error.code === "ENOENT")
    })
}

export type MemoryFilesystem = {
    filesystem: PluginFilesystem
    files: Map<string, string>
    mkdirs: string[]
}

/** Fixed, realistic epoch milliseconds the fake reports when no mtime is configured. */
const DEFAULT_MTIME_MS = 1_700_000_000_000

export type MemoryFilesystemOptions = {
    files?: Record<string, string>
    failMkdir?: boolean
    /** Modification time reported by `stat`; defaults to a fixed realistic epoch. */
    mtimeMs?: number
}

/** In-memory filesystem fake for loading-log and version unit tests. */
export function memoryFilesystem(options: MemoryFilesystemOptions = {}): MemoryFilesystem {
    const files = new Map(Object.entries(options.files ?? {}))
    const mkdirs: string[] = []
    const key = (path: string | URL): string => (typeof path === "string" ? path : path.href)
    const content = (path: string): string => {
        const value = files.get(path)
        if (value === undefined) {
            throw Object.assign(new Error(`missing file: ${path}`), { code: "ENOENT" })
        }
        return value
    }
    return {
        files,
        mkdirs,
        filesystem: {
            resolve: (...segments) => segments.join("/"),
            join: (...segments) => segments.join("/"),
            dirname: (path) => path.slice(0, path.lastIndexOf("/")),
            exists: (path) => files.has(path),
            stat: (path) => ({ size: Buffer.byteLength(content(path)), mtimeMs: options.mtimeMs ?? DEFAULT_MTIME_MS }),
            read: (path) => content(key(path)),
            append: (path, data) => {
                files.set(path, (files.get(path) ?? "") + data)
            },
            writeNew: (path, data) => {
                if (files.has(path)) {
                    throw Object.assign(new Error(`file exists: ${path}`), { code: "EEXIST" })
                }
                files.set(path, data)
            },
            /**
             * Record the requested directory. The port creates missing parents,
             * so the fake records the leaf path and treats parents as implicit.
             */
            mkdir: (path) => {
                if (options.failMkdir) {
                    throw new Error(`cannot create: ${path}`)
                }
                mkdirs.push(path)
            },
            rename: (from, to) => {
                files.set(to, content(from))
                files.delete(from)
            },
            link: (from, to) => {
                if (files.has(to)) {
                    throw Object.assign(new Error(`file exists: ${to}`), { code: "EEXIST" })
                }
                files.set(to, content(from))
            },
            unlink: (path) => {
                if (!files.delete(path)) {
                    throw Object.assign(new Error(`missing file: ${path}`), { code: "ENOENT" })
                }
            },
            remove: (path) => {
                files.delete(path)
            },
        },
    }
}
