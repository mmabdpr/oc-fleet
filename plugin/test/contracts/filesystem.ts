import assert from "node:assert/strict"
import { mkdtempSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import test, { type TestContext } from "node:test"
import { fileURLToPath, pathToFileURL } from "node:url"
import { nodeFilesystem, type PluginFilesystem } from "../../src/ports.ts"
import { defineContractSuite, errorCode, type ContractCase, type ContractImplementation } from "./contract-suite.ts"

// Boundary kind (R-0003): contract tests for every PluginFilesystem
// implementation, plus the in-memory fake and the crash-test doubles used by
// collaboration tests. Each case is one semantic behavior the loading log,
// version lookup, and file-backed maintenance lease rely on.
//
// The same cases run against the real Node adapter and the memory fake, so the
// fake cannot drift away from the adapter. The crash doubles are separate
// implementations whose only job is to raise the failure responses the real
// filesystem raises; together they cover the contract's ENOENT, EEXIST, and
// permission failure classes. A collaboration test that stubs a filesystem
// result must point at one of these cases, and an expectation must match the
// action the case describes.

export type FilesystemContractSubject = {
    filesystem: PluginFilesystem
    root: string
}

function nodeFilesystemSubject(t: TestContext): FilesystemContractSubject {
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-filesystem-"))
    t.after(() => rmSync(root, { recursive: true, force: true }))
    return { filesystem: nodeFilesystem, root }
}

function memoryFilesystemSubject(): FilesystemContractSubject {
    const memory = memoryFilesystem()
    return { filesystem: memory.filesystem, root: "/repo" }
}

const filesystemCases: readonly ContractCase<FilesystemContractSubject>[] = [
    {
        name: "resolve composes an absolute path",
        run(_t, subject) {
            // Arrange
            const segments = [subject.root, "nested", "loading.jsonl"]

            // Act
            const path = subject.filesystem.resolve(...segments)

            // Assert
            assert.equal(path, resolve(...segments))
        },
    },
    {
        name: "join composes path segments",
        run(_t, subject) {
            // Arrange
            const segments = ["alpha", "beta", "gamma"]

            // Act
            const path = subject.filesystem.join(...segments)

            // Assert
            assert.equal(path, join(...segments))
        },
    },
    {
        name: "dirname returns the parent directory",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "nested", "loading.jsonl")

            // Act
            const parent = subject.filesystem.dirname(path)

            // Assert
            assert.equal(parent, subject.filesystem.join(subject.root, "nested"))
        },
    },
    {
        name: "mkdir creates the directory and its missing parents",
        run(_t, subject) {
            // Arrange
            const directory = subject.filesystem.join(subject.root, "nested", "logs")

            // Act
            subject.filesystem.mkdir(directory)

            // Assert
            assert.equal(subject.filesystem.exists(directory), true)
        },
    },
    {
        name: "mkdir accepts an existing directory",
        run(_t, subject) {
            // Arrange
            const directory = subject.filesystem.join(subject.root, "nested", "logs")
            subject.filesystem.mkdir(directory)

            // Act
            const attempt = () => subject.filesystem.mkdir(directory)

            // Assert
            assert.doesNotThrow(attempt)
        },
    },
    {
        name: "writeNew creates a file that exists, reads, and reports its size",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "maintenance.lock")
            const content = '{"owner":"a"}'

            // Act
            subject.filesystem.writeNew(path, content)

            // Assert
            assert.equal(subject.filesystem.exists(path), true)
            assert.equal(subject.filesystem.read(path), content)
            assert.equal(subject.filesystem.stat(path).size, Buffer.byteLength(content))
        },
    },
    {
        name: "writeNew refuses to overwrite an existing file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "maintenance.lock")
            subject.filesystem.writeNew(path, "holder")

            // Act
            const attempt = () => subject.filesystem.writeNew(path, "challenger")

            // Assert
            assert.throws(attempt, (error: unknown) => errorCode(error) === "EEXIST")
            assert.equal(subject.filesystem.read(path), "holder")
        },
    },
    {
        name: "append creates a missing file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "loading.jsonl")

            // Act
            subject.filesystem.append(path, "first\n")

            // Assert
            assert.equal(subject.filesystem.exists(path), true)
            assert.equal(subject.filesystem.read(path), "first\n")
        },
    },
    {
        name: "append adds to an existing file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "loading.jsonl")
            subject.filesystem.writeNew(path, "first\n")

            // Act
            subject.filesystem.append(path, "second\n")

            // Assert
            assert.equal(subject.filesystem.read(path), "first\nsecond\n")
        },
    },
    {
        name: "read returns UTF-8 text from a path",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "package.json")
            const content = '{"version":"1.2.3"}'
            subject.filesystem.writeNew(path, content)

            // Act
            const read = subject.filesystem.read(path)

            // Assert
            assert.equal(read, content)
        },
    },
    {
        name: "readBytes returns the raw bytes of a file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "package.json")
            subject.filesystem.writeNew(path, "caf\u00e9")

            // Act
            const bytes = subject.filesystem.readBytes(path)

            // Assert
            assert.deepEqual([...bytes], [0x63, 0x61, 0x66, 0xc3, 0xa9])
        },
    },
    {
        name: "readBytes reports a missing file as ENOENT",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "absent.json")

            // Act
            const attempt = () => subject.filesystem.readBytes(path)

            // Assert
            assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
        },
    },
    {
        name: "read accepts a file URL",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "package.json")
            const content = '{"version":"1.2.3"}'
            subject.filesystem.writeNew(path, content)

            // Act
            const read = subject.filesystem.read(pathToFileURL(path))

            // Assert
            assert.equal(read, content)
        },
    },
    {
        name: "stat reports the byte size and a realistic modification time",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "loading.jsonl")
            subject.filesystem.writeNew(path, "hello")

            // Act
            const metadata = subject.filesystem.stat(path)

            // Assert
            assert.equal(metadata.size, 5)
            assert.equal(Number.isFinite(metadata.mtimeMs), true)
            assert.ok(metadata.mtimeMs >= 0)
        },
    },
    {
        name: "stat reports a missing path as ENOENT",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "missing.lock")

            // Act
            const attempt = () => subject.filesystem.stat(path)

            // Assert
            assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
        },
    },
    {
        name: "exists reports a missing path as absent",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "absent.txt")

            // Act
            const present = subject.filesystem.exists(path)

            // Assert
            assert.equal(present, false)
        },
    },
    {
        name: "rename moves the file and its content",
        run(_t, subject) {
            // Arrange
            const source = subject.filesystem.join(subject.root, "loading.jsonl")
            const target = subject.filesystem.join(subject.root, "loading.jsonl.1")
            subject.filesystem.writeNew(source, "content")

            // Act
            subject.filesystem.rename(source, target)

            // Assert
            assert.equal(subject.filesystem.exists(source), false)
            assert.equal(subject.filesystem.read(target), "content")
        },
    },
    {
        name: "link shares the source content",
        run(_t, subject) {
            // Arrange
            const source = subject.filesystem.join(subject.root, "maintenance.lock")
            const target = subject.filesystem.join(subject.root, "maintenance.lock.release")
            subject.filesystem.writeNew(source, "owner")

            // Act
            subject.filesystem.link(source, target)

            // Assert
            assert.equal(subject.filesystem.read(target), "owner")
            assert.equal(subject.filesystem.stat(target).size, subject.filesystem.stat(source).size)
        },
    },
    {
        name: "link shares later appends to the source",
        run(_t, subject) {
            // Arrange
            const source = subject.filesystem.join(subject.root, "maintenance.lock")
            const target = subject.filesystem.join(subject.root, "maintenance.lock.release")
            subject.filesystem.writeNew(source, "owner")
            subject.filesystem.link(source, target)

            // Act
            subject.filesystem.append(source, "-next")

            // Assert
            assert.equal(subject.filesystem.read(target), "owner-next")
            assert.equal(subject.filesystem.stat(target).size, subject.filesystem.stat(source).size)
        },
    },
    {
        name: "link refuses an existing target",
        run(_t, subject) {
            // Arrange
            const source = subject.filesystem.join(subject.root, "maintenance.lock")
            const target = subject.filesystem.join(subject.root, "maintenance.lock.release")
            subject.filesystem.writeNew(source, "owner")
            subject.filesystem.writeNew(target, "holder")

            // Act
            const attempt = () => subject.filesystem.link(source, target)

            // Assert
            assert.throws(attempt, (error: unknown) => errorCode(error) === "EEXIST")
            assert.equal(subject.filesystem.read(target), "holder")
        },
    },
    {
        name: "unlink removes the file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "maintenance.lock.release")
            subject.filesystem.writeNew(path, "owner")

            // Act
            subject.filesystem.unlink(path)

            // Assert
            assert.equal(subject.filesystem.exists(path), false)
        },
    },
    {
        name: "unlink reports a missing file as ENOENT",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "maintenance.lock.release")

            // Act
            const attempt = () => subject.filesystem.unlink(path)

            // Assert
            assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
        },
    },
    {
        name: "remove deletes the file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "loading.jsonl.1")
            subject.filesystem.writeNew(path, "content")

            // Act
            subject.filesystem.remove(path)

            // Assert
            assert.equal(subject.filesystem.exists(path), false)
        },
    },
    {
        name: "remove tolerates a missing file",
        run(_t, subject) {
            // Arrange
            const path = subject.filesystem.join(subject.root, "loading.jsonl.1")

            // Act
            const attempt = () => subject.filesystem.remove(path)

            // Assert
            assert.doesNotThrow(attempt)
            assert.equal(subject.filesystem.exists(path), false)
        },
    },
]

const filesystemImplementations: readonly ContractImplementation<FilesystemContractSubject>[] = [
    { name: "node", create: nodeFilesystemSubject },
    { name: "memory", create: () => memoryFilesystemSubject() },
]

export function defineFilesystemContracts(): void {
    defineContractSuite("filesystem", filesystemImplementations, filesystemCases)
    defineFilesystemCrashDoubleContracts()
}

// ---------------------------------------------------------------------------
// Crash-test doubles. The real filesystem raises ENOENT for a missing path,
// EEXIST for a create-new collision, and EACCES/EPERM when the process lacks
// permission. Each double below is a purpose-built failure supplier for one of
// those classes; no double implements the happy path, and together they cover
// the failure responses clients must handle.
// ---------------------------------------------------------------------------

type FilesystemFailureCode = "ENOENT" | "EEXIST" | "EACCES"

function filesystemFailure(operation: string, path: string, code: FilesystemFailureCode): NodeJS.ErrnoException {
    return Object.assign(new Error(`${operation} failed for ${path}`), { code })
}

function pathOnlyFilesystem(): Pick<PluginFilesystem, "resolve" | "join" | "dirname" | "exists"> {
    return {
        resolve: (...segments) => segments.join("/"),
        join: (...segments) => segments.join("/"),
        dirname: (path) => path.slice(0, path.lastIndexOf("/")),
        exists: () => false,
    }
}

/** A path whose every read reports that the file vanished. */
export function missingFileFilesystem(): PluginFilesystem {
    return {
        ...pathOnlyFilesystem(),
        stat: (path) => {
            throw filesystemFailure("stat", path, "ENOENT")
        },
        read: (path) => {
            throw filesystemFailure("read", String(path), "ENOENT")
        },
        readBytes: (path) => {
            throw filesystemFailure("read", path, "ENOENT")
        },
        append: (path) => {
            throw filesystemFailure("append", path, "ENOENT")
        },
        writeNew: (path) => {
            throw filesystemFailure("writeNew", path, "ENOENT")
        },
        mkdir: (path) => {
            throw filesystemFailure("mkdir", path, "ENOENT")
        },
        rename: (from) => {
            throw filesystemFailure("rename", from, "ENOENT")
        },
        link: (from) => {
            throw filesystemFailure("link", from, "ENOENT")
        },
        unlink: (path) => {
            throw filesystemFailure("unlink", path, "ENOENT")
        },
        remove: () => undefined,
    }
}

/** A filesystem that already holds the lease, so create-new operations collide. */
export function existingLeaseFilesystem(): PluginFilesystem {
    return {
        ...pathOnlyFilesystem(),
        exists: () => true,
        stat: () => ({ size: 1, mtimeMs: 0 }),
        read: () => "content",
        readBytes: () => new TextEncoder().encode("content"),
        append: () => undefined,
        writeNew: (path) => {
            throw filesystemFailure("writeNew", path, "EEXIST")
        },
        mkdir: () => undefined,
        rename: () => undefined,
        link: (_from, to) => {
            throw filesystemFailure("link", to, "EEXIST")
        },
        unlink: () => undefined,
        remove: () => undefined,
    }
}

/** A filesystem whose writes and directory creation lack permission. */
export function readOnlyFilesystem(): PluginFilesystem {
    return {
        ...pathOnlyFilesystem(),
        exists: () => true,
        stat: () => ({ size: 1, mtimeMs: 0 }),
        read: () => "content",
        readBytes: () => new TextEncoder().encode("content"),
        append: (path) => {
            throw filesystemFailure("append", path, "EACCES")
        },
        writeNew: (path) => {
            throw filesystemFailure("writeNew", path, "EACCES")
        },
        mkdir: (path) => {
            throw filesystemFailure("mkdir", path, "EACCES")
        },
        rename: (from) => {
            throw filesystemFailure("rename", from, "EACCES")
        },
        link: (from) => {
            throw filesystemFailure("link", from, "EACCES")
        },
        unlink: (path) => {
            throw filesystemFailure("unlink", path, "EACCES")
        },
        remove: (path) => {
            throw filesystemFailure("remove", path, "EACCES")
        },
    }
}

function defineFilesystemCrashDoubleContracts(): void {
    test("crash double contract: missing-file stat raises the ENOENT the adapter raises for a missing path", () => {
        // Arrange
        const filesystem = missingFileFilesystem()

        // Act
        const attempt = () => filesystem.stat("/repo/missing.lock")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
    })

    test("crash double contract: missing-file read raises the ENOENT the adapter raises for a missing path", () => {
        // Arrange
        const filesystem = missingFileFilesystem()

        // Act
        const attempt = () => filesystem.read("/repo/missing.jsonl")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
    })

    test("crash double contract: missing-file unlink raises the ENOENT the adapter raises for a missing path", () => {
        // Arrange
        const filesystem = missingFileFilesystem()

        // Act
        const attempt = () => filesystem.unlink("/repo/missing.lock")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "ENOENT")
    })

    test("crash double contract: existing-lease writeNew raises the EEXIST the adapter raises for a collision", () => {
        // Arrange
        const filesystem = existingLeaseFilesystem()

        // Act
        const attempt = () => filesystem.writeNew("/repo/maintenance.lock", "challenger")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "EEXIST")
    })

    test("crash double contract: existing-lease link raises the EEXIST the adapter raises for a collision", () => {
        // Arrange
        const filesystem = existingLeaseFilesystem()

        // Act
        const attempt = () => filesystem.link("/repo/maintenance.lock", "/repo/maintenance.lock.release")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "EEXIST")
    })

    test("crash double contract: read-only writeNew raises the permission failure class", () => {
        // Arrange
        const filesystem = readOnlyFilesystem()

        // Act
        const attempt = () => filesystem.writeNew("/repo/maintenance.lock", "owner")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "EACCES")
    })

    test("crash double contract: read-only mkdir raises the permission failure class", () => {
        // Arrange
        const filesystem = readOnlyFilesystem()

        // Act
        const attempt = () => filesystem.mkdir("/repo/.fleet/logs")

        // Assert
        assert.throws(attempt, (error: unknown) => errorCode(error) === "EACCES")
    })
}

// ---------------------------------------------------------------------------
// In-memory fake used by contract and version collaboration tests. It is a
// faithful implementation of the same contract, so the suite above runs it
// against every case instead of only the production adapter.
// ---------------------------------------------------------------------------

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

/**
 * One in-memory file. Hard links share the inode, so appending through one path
 * is visible through every path attached to the same node.
 */
type MemoryInode = {
    content: string
    paths: Set<string>
}

/** In-memory filesystem fake for contract and version unit tests. */
export function memoryFilesystem(options: MemoryFilesystemOptions = {}): MemoryFilesystem {
    const files = new Map(Object.entries(options.files ?? {}))
    const inodes = new Map<string, MemoryInode>()
    for (const [path, value] of files) {
        inodes.set(path, { content: value, paths: new Set([path]) })
    }
    const mkdirs: string[] = []
    const directories = new Set<string>()
    const inode = (path: string): MemoryInode => {
        const value = inodes.get(path)
        if (value === undefined) {
            throw filesystemFailure("read", path, "ENOENT")
        }
        return value
    }
    const sync = (node: MemoryInode): void => {
        for (const member of node.paths) {
            files.set(member, node.content)
        }
    }
    const attach = (path: string, node: MemoryInode): void => {
        node.paths.add(path)
        inodes.set(path, node)
        files.set(path, node.content)
    }
    const detach = (path: string): MemoryInode | undefined => {
        const node = inodes.get(path)
        if (node === undefined) {
            return undefined
        }
        inodes.delete(path)
        node.paths.delete(path)
        files.delete(path)
        return node
    }
    const exists = (path: string): boolean => inodes.has(path) || directories.has(path)
    const rememberDirectory = (path: string): void => {
        mkdirs.push(path)
        let current = path
        while (current.length > 0 && !directories.has(current)) {
            directories.add(current)
            const parent = current.slice(0, current.lastIndexOf("/"))
            if (parent === current || parent.length === 0) {
                break
            }
            current = parent
        }
    }
    return {
        files,
        mkdirs,
        filesystem: {
            resolve: (...segments) => segments.join("/"),
            join: (...segments) => segments.join("/"),
            dirname: (path) => path.slice(0, path.lastIndexOf("/")),
            exists,
            stat: (path) => ({
                size: Buffer.byteLength(inode(path).content),
                mtimeMs: options.mtimeMs ?? DEFAULT_MTIME_MS,
            }),
            readBytes: (path) => new TextEncoder().encode(inode(path).content),
            read: (path) => {
                if (typeof path !== "string") {
                    const direct = files.get(path.href)
                    return direct ?? inode(fileURLToPath(path)).content
                }
                return inode(path).content
            },
            append: (path, data) => {
                const node = inodes.get(path)
                if (node === undefined) {
                    attach(path, { content: data, paths: new Set() })
                    return
                }
                node.content += data
                sync(node)
            },
            writeNew: (path, data) => {
                if (exists(path)) {
                    throw filesystemFailure("writeNew", path, "EEXIST")
                }
                attach(path, { content: data, paths: new Set() })
            },
            /**
             * Record the requested directory and treat its parents as implicit.
             * The port creates missing parents, so the fake mirrors that
             * behavior without a real tree.
             */
            mkdir: (path) => {
                if (options.failMkdir) {
                    throw new Error(`cannot create: ${path}`)
                }
                rememberDirectory(path)
            },
            rename: (from, to) => {
                const node = inode(from)
                detach(to)
                detach(from)
                attach(to, node)
            },
            link: (from, to) => {
                if (exists(to)) {
                    throw filesystemFailure("link", to, "EEXIST")
                }
                attach(to, inode(from))
            },
            unlink: (path) => {
                if (detach(path) === undefined) {
                    throw filesystemFailure("unlink", path, "ENOENT")
                }
            },
            remove: (path) => {
                detach(path)
            },
        },
    }
}
