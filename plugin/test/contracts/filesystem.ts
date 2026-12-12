import assert from "node:assert/strict"
import { existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import test, { type TestContext } from "node:test"
import { pathToFileURL } from "node:url"
import { nodeFilesystem, type PluginFilesystem } from "../../src/ports.ts"

// Boundary kind (R-0003): contract tests for the real filesystem adapter plus
// an in-memory fake for state-based unit and collaboration tests. Each contract
// expectation is one filesystem behavior the loading log and version lookup
// rely on.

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
}

export type MemoryFilesystem = {
    filesystem: PluginFilesystem
    files: Map<string, string>
    mkdirs: string[]
}

export type MemoryFilesystemOptions = {
    files?: Record<string, string>
    failMkdir?: boolean
}

/** In-memory filesystem fake for loading-log and version unit tests. */
export function memoryFilesystem(options: MemoryFilesystemOptions = {}): MemoryFilesystem {
    const files = new Map(Object.entries(options.files ?? {}))
    const mkdirs: string[] = []
    const key = (path: string | URL): string => (typeof path === "string" ? path : path.href)
    const content = (path: string): string => {
        const value = files.get(path)
        if (value === undefined) {
            throw new Error(`missing file: ${path}`)
        }
        return value
    }
    return {
        files,
        mkdirs,
        filesystem: {
            resolve: (...segments) => segments.join("/"),
            dirname: (path) => path.slice(0, path.lastIndexOf("/")),
            exists: (path) => files.has(path),
            stat: (path) => ({ size: Buffer.byteLength(content(path)) }),
            read: (path) => content(key(path)),
            append: (path, data) => {
                files.set(path, (files.get(path) ?? "") + data)
            },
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
            remove: (path) => {
                files.delete(path)
            },
        },
    }
}
