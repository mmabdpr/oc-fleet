// State-based unit tests for board root resolution policy and thin
// external-boundary integration tests for the Node filesystem/Git probes. The
// policy tests use an owned probe double; the adapter tests create temporary
// real Git repositories and linked worktrees with an isolated Git environment.
import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { mkdirSync, mkdtempSync, realpathSync, rmSync, symlinkSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { createBoardRootQuery } from "../src/board-root.ts"
import type { BoardRootProbe, BoardRootProbeResult, GitIdentity } from "../src/board-root.ts"
import { createNodeBoardRootQuery } from "../src/board-root-node.ts"

function ok<T>(value: T): BoardRootProbeResult<T> {
    return { ok: true, value }
}

function failure<T = never>(reason: "missing" | "unreadable" | "failed"): BoardRootProbeResult<T> {
    return { ok: false, reason }
}

type ProbeScript = {
    realPath?: (path: string) => BoardRootProbeResult<string> | Promise<BoardRootProbeResult<string>>
    gitIdentity?: (
        path: string,
    ) => BoardRootProbeResult<GitIdentity | null> | Promise<BoardRootProbeResult<GitIdentity | null>>
    hasBoard?: (root: string) => BoardRootProbeResult<boolean> | Promise<BoardRootProbeResult<boolean>>
}

function scriptedProbe(script: ProbeScript = {}) {
    const calls = {
        realPath: [] as string[],
        gitIdentity: [] as string[],
        hasBoard: [] as string[],
    }
    const probe: BoardRootProbe = {
        async realPath(path) {
            calls.realPath.push(path)
            return await (script.realPath ? script.realPath(path) : ok(path))
        },
        async gitIdentity(path) {
            calls.gitIdentity.push(path)
            return await (script.gitIdentity ? script.gitIdentity(path) : ok(null))
        },
        async hasBoard(root) {
            calls.hasBoard.push(root)
            return await (script.hasBoard ? script.hasBoard(root) : ok(false))
        },
    }
    return { probe, calls }
}

function queryFor(script: ProbeScript = {}) {
    const { probe, calls } = scriptedProbe(script)
    return { query: createBoardRootQuery(probe), calls }
}

function mainIdentity(root = "/main", commonDir = `${root}/.git`): GitIdentity {
    return { topLevel: root, commonDir }
}

// ---------------------------------------------------------------------------
// Root policy: state-based unit tests
// ---------------------------------------------------------------------------

test("resolves a main checkout with a board to its own root", async () => {
    // Arrange
    const { query, calls } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "/main", canonical: "/other" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: false })
    assert.deepEqual(calls.hasBoard, ["/main"])
})

test("resolves a nested managed worktree path to the main board", async () => {
    // Arrange
    const directory = "/main/.fleet/worktrees/task/src"
    const { query, calls } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok({ topLevel: "/main/.fleet/worktrees/task", commonDir: "/main/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: true })
    assert.deepEqual(calls.hasBoard, ["/main"])
})

test("resolves a linked sibling worktree to the main board", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/sibling"),
        gitIdentity: () => ok({ topLevel: "/sibling", commonDir: "/main/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "/sibling" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: true })
})

test("resolves a subdirectory of the main checkout to the main board", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main/packages/app"),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "/main/packages/app" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: false })
})

test("keeps an ordinary non-Fleet location at its own real directory", async () => {
    // Arrange
    const { query, calls } = queryFor({
        realPath: () => ok("/workspace"),
        gitIdentity: () => ok(null),
    })

    // Act
    const result = await query.resolve({ directory: "/workspace" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/workspace", worktree: false })
    assert.deepEqual(calls.hasBoard, [])
})

test("ignores a misleading canonical hint for an ordinary location", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/workspace"),
        gitIdentity: () => ok(null),
    })

    // Act
    const result = await query.resolve({ directory: "/workspace", canonical: "/main" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/workspace", worktree: false })
})

test("does not treat a path whose component only starts with worktrees as managed", async () => {
    // Arrange
    const directory = "/repo/.fleet/worktrees-archive/task"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok(null),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: true, root: directory, worktree: false })
})

test("fails closed for a managed path without Git linkage", async () => {
    // Arrange
    const directory = "/orphan/.fleet/worktrees/task"
    const { query, calls } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok(null),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
    assert.deepEqual(calls.hasBoard, [])
})

test("fails closed for a managed path whose linked main board is missing", async () => {
    // Arrange
    const directory = "/orphan/.fleet/worktrees/task"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok({ topLevel: directory, commonDir: "/orphan/.git" }),
        hasBoard: () => ok(false),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
})

test("fails closed for an unlinked managed directory inside the main checkout", async () => {
    // Arrange
    const directory = "/main/.fleet/worktrees/task"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
})

test("fails closed for an unlinked managed directory inside a linked sibling checkout", async () => {
    // Arrange
    const directory = "/sibling/.fleet/worktrees/task"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok({ topLevel: "/sibling", commonDir: "/main/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
})

test("fails closed for an unlinked managed directory inside another managed worktree", async () => {
    // Arrange
    const directory = "/main/.fleet/worktrees/task/.fleet/worktrees/nested"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok({ topLevel: "/main/.fleet/worktrees/task", commonDir: "/main/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
})

test("keeps a main checkout without a board at its own directory and owns its ticker", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => ok(false),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: false })
})

test("keeps a linked worktree without a main board at its own directory with existing behavior", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/sibling"),
        gitIdentity: () => ok({ topLevel: "/sibling", commonDir: "/main/.git" }),
        hasBoard: () => ok(false),
    })

    // Act
    const result = await query.resolve({ directory: "/sibling" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/sibling", worktree: false })
})

test("rejects a missing directory as missing_location", async () => {
    // Arrange
    const { query, calls } = queryFor()

    // Act
    const result = await query.resolve({ directory: "  " })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "missing_location" })
    assert.deepEqual(calls.realPath, [])
})

test("rejects an absent directory property as missing_location", async () => {
    // Arrange
    const { query } = queryFor()

    // Act
    const result = await query.resolve({})

    // Assert
    assert.deepEqual(result, { ok: false, reason: "missing_location" })
})

test("rejects a relative directory as ambiguous_location", async () => {
    // Arrange
    const { query, calls } = queryFor()

    // Act
    const result = await query.resolve({ directory: "relative/path" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "ambiguous_location" })
    assert.deepEqual(calls.realPath, [])
})

for (const [label, probeResult, expected] of [
    ["missing", failure("missing"), "missing_location"],
    ["unreadable", failure("unreadable"), "unreadable_location"],
    ["failed", failure("failed"), "probe_failed"],
] as const) {
    test(`maps a ${label} real-path probe result to ${expected}`, async () => {
        // Arrange
        const { query } = queryFor({ realPath: () => probeResult })

        // Act
        const result = await query.resolve({ directory: "/missing" })

        // Assert
        assert.deepEqual(result, { ok: false, reason: expected })
    })
}

test("rejects a non-absolute real-path probe result as probe_failed", async () => {
    // Arrange
    const { query } = queryFor({ realPath: () => ok("relative") })

    // Act
    const result = await query.resolve({ directory: "/missing" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "probe_failed" })
})

test("rejects a blank real-path probe result as probe_failed", async () => {
    // Arrange
    const { query } = queryFor({ realPath: () => ok("   ") })

    // Act
    const result = await query.resolve({ directory: "/missing" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "probe_failed" })
})

test("maps a failed Git identity probe to probe_failed", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => failure("failed"),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "probe_failed" })
})

for (const [label, identity] of [
    ["a non-string top level", { topLevel: undefined, commonDir: "/main/.git" }],
    ["a non-string common directory", { topLevel: "/main", commonDir: undefined }],
    ["a relative top level", { topLevel: "relative", commonDir: "/main/.git" }],
    ["a relative common directory", { topLevel: "/main", commonDir: "relative/.git" }],
] as const) {
    test(`rejects Git identity with ${label} as ambiguous_location`, async () => {
        // Arrange
        const { query } = queryFor({
            realPath: () => ok("/main"),
            gitIdentity: () => ok(identity as unknown as GitIdentity),
        })

        // Act
        const result = await query.resolve({ directory: "/main" })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "ambiguous_location" })
    })
}

test("rejects a directory outside the reported Git top level as ambiguous_location", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok({ topLevel: "/other", commonDir: "/main/.git" }),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "ambiguous_location" })
})

test("rejects a Git top level deeper than the directory as ambiguous_location", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok({ topLevel: "/main/deep", commonDir: "/main/.git" }),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "ambiguous_location" })
})

test("maps a failed board existence probe to probe_failed", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => failure("failed"),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "probe_failed" })
})

test("fails closed for a managed path whose common Git directory cannot derive a main checkout", async () => {
    // Arrange
    const directory = "/orphan/.fleet/worktrees/task"
    const { query } = queryFor({
        realPath: () => ok(directory),
        gitIdentity: () => ok({ topLevel: directory, commonDir: "/orphan/custom-git-dir" }),
    })

    // Act
    const result = await query.resolve({ directory })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
})

test("keeps an ordinary location when the common Git directory cannot derive a main checkout", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/ordinary"),
        gitIdentity: () => ok({ topLevel: "/ordinary", commonDir: "/ordinary/custom-git-dir" }),
    })

    // Act
    const result = await query.resolve({ directory: "/ordinary" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/ordinary", worktree: false })
})

test("normalizes a real path with a trailing separator", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main/"),
        gitIdentity: () => ok(mainIdentity()),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "/main/" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "/main", worktree: false })
})

test("resolves a Windows main checkout path", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("C:\\Repo\\"),
        gitIdentity: () => ok({ topLevel: "C:\\Repo", commonDir: "C:\\Repo\\.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "C:\\Repo" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: false })
})

test("resolves a Windows path written with forward separators", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("C:/Repo/"),
        gitIdentity: () => ok({ topLevel: "C:/Repo", commonDir: "C:/Repo/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "C:/Repo" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: false })
})

test("normalizes Windows mixed separators in the directory and Git identity", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("C:\\Repo\\"),
        gitIdentity: () => ok({ topLevel: "C:/Repo", commonDir: "C:/Repo/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "C:\\Repo" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: false })
})

test("normalizes a lowercase Windows drive letter", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("c:/Repo"),
        gitIdentity: () => ok({ topLevel: "C:\\Repo", commonDir: "c:\\Repo\\.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "c:/Repo" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: false })
})

test("normalizes a linked Windows worktree to a backslash main root", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("c:/Sibling"),
        gitIdentity: () => ok({ topLevel: "C:\\Sibling", commonDir: "c:/Repo/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "c:/Sibling" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: true })
})

test("normalizes a UNC path written with forward separators to a backslash root", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("//server/share/repo/"),
        gitIdentity: () => ok({ topLevel: "\\\\server\\share\\repo", commonDir: "//server/share/repo/.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "//server/share/repo" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "\\\\server\\share\\repo", worktree: false })
})

test("rejects a Git identity whose path prefix differs from the resolved location", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("/main"),
        gitIdentity: () => ok({ topLevel: "C:\\Main", commonDir: "C:\\Main\\.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "/main" })

    // Assert
    assert.deepEqual(result, { ok: false, reason: "ambiguous_location" })
})

test("resolves a Windows linked worktree path", async () => {
    // Arrange
    const { query } = queryFor({
        realPath: () => ok("C:\\Sibling"),
        gitIdentity: () => ok({ topLevel: "C:\\Sibling", commonDir: "C:\\Repo\\.git" }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: "C:\\Sibling" })

    // Assert
    assert.deepEqual(result, { ok: true, root: "C:\\Repo", worktree: true })
})

test("resolves a UNC main checkout path", async () => {
    // Arrange
    const root = "\\\\server\\share\\repo"
    const { query } = queryFor({
        realPath: () => ok(root),
        gitIdentity: () => ok({ topLevel: root, commonDir: `${root}\\.git` }),
        hasBoard: () => ok(true),
    })

    // Act
    const result = await query.resolve({ directory: root })

    // Assert
    assert.deepEqual(result, { ok: true, root, worktree: false })
})

// ---------------------------------------------------------------------------
// Production Node probe adapter: thin external-boundary integration tests
// ---------------------------------------------------------------------------

type GitFixture = {
    temp: string
    home: string
    main: string
    sibling: string
    managed: string
    second: string
    env: NodeJS.ProcessEnv
}

function createGitRepo(root: string, env: NodeJS.ProcessEnv): string {
    mkdirSync(root, { recursive: true })
    writeFileSync(join(root, "README.md"), "fixture\n")
    runGit(root, ["init", "--initial-branch=main"], env)
    runGit(root, ["add", "README.md"], env)
    runGit(root, ["-c", "commit.gpgsign=false", "commit", "-m", "fixture"], env)
    return realpathSync(root)
}

function createGitFixture(): GitFixture {
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const home = join(temp, "home")
    const env = isolatedGitEnv(home)
    const main = createGitRepo(join(temp, "main"), env)
    mkdirSync(join(main, ".fleet", "worktrees"), { recursive: true })
    writeFileSync(join(main, ".fleet", "board.sqlite3"), "")
    const sibling = join(temp, "sibling")
    runGit(main, ["worktree", "add", "--detach", sibling, "HEAD"], env)
    const managed = join(main, ".fleet", "worktrees", "task")
    runGit(main, ["worktree", "add", "--detach", managed, "HEAD"], env)
    const second = createGitRepo(join(temp, "second"), env)
    mkdirSync(join(second, ".fleet"), { recursive: true })
    writeFileSync(join(second, ".fleet", "board.sqlite3"), "")
    return { temp, home, main, sibling: realpathSync(sibling), managed: realpathSync(managed), second, env }
}

function isolatedGitEnv(home: string): NodeJS.ProcessEnv {
    mkdirSync(home, { recursive: true })
    const config = join(home, ".gitconfig")
    writeFileSync(config, "")
    writeFileSync(join(home, ".gitconfig-system"), "")
    return {
        PATH: process.env.PATH,
        HOME: home,
        GIT_CONFIG_GLOBAL: config,
        GIT_CONFIG_SYSTEM: join(home, ".gitconfig-system"),
        GIT_CONFIG_NOSYSTEM: "1",
        XDG_CONFIG_HOME: join(home, ".config"),
        GIT_AUTHOR_NAME: "Fixture",
        GIT_AUTHOR_EMAIL: "fixture@example.invalid",
        GIT_COMMITTER_NAME: "Fixture",
        GIT_COMMITTER_EMAIL: "fixture@example.invalid",
        GIT_TERMINAL_PROMPT: "0",
        LC_ALL: "C",
    }
}

function runGit(cwd: string, args: string[], env: NodeJS.ProcessEnv): string {
    const result = spawnSync("git", args, { cwd, env, encoding: "utf8" })
    assert.equal(result.status, 0, `git ${args.join(" ")} failed: ${result.stderr}`)
    return result.stdout
}

function cleanupFixture(fixture: GitFixture): void {
    rmSync(fixture.temp, { recursive: true, force: true })
}

test("production resolver keeps the main checkout board root", async () => {
    // Arrange
    const fixture = createGitFixture()
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: fixture.main })

        // Assert
        assert.deepEqual(result, { ok: true, root: fixture.main, worktree: false })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver maps a linked sibling worktree to the main board", async () => {
    // Arrange
    const fixture = createGitFixture()
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: fixture.sibling })

        // Assert
        assert.deepEqual(result, { ok: true, root: fixture.main, worktree: true })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver maps a nested managed worktree path to the main board", async () => {
    // Arrange
    const fixture = createGitFixture()
    const query = createNodeBoardRootQuery({ env: fixture.env })
    const nested = join(fixture.managed, "src")
    mkdirSync(nested, { recursive: true })
    try {
        // Act
        const result = await query.resolve({ directory: nested })

        // Assert
        assert.deepEqual(result, { ok: true, root: fixture.main, worktree: true })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver maps a main-checkout subdirectory to the main board", async () => {
    // Arrange
    const fixture = createGitFixture()
    const query = createNodeBoardRootQuery({ env: fixture.env })
    const nested = join(fixture.main, "src")
    mkdirSync(nested, { recursive: true })
    try {
        // Act
        const result = await query.resolve({ directory: nested })

        // Assert
        assert.deepEqual(result, { ok: true, root: fixture.main, worktree: false })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver fails closed for an unlinked managed directory under the main checkout", async () => {
    // Arrange
    const fixture = createGitFixture()
    const unlinked = join(fixture.main, ".fleet", "worktrees", "unlinked")
    mkdirSync(unlinked, { recursive: true })
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: unlinked })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver fails closed for an unlinked managed directory under a sibling checkout", async () => {
    // Arrange
    const fixture = createGitFixture()
    const unlinked = join(fixture.sibling, ".fleet", "worktrees", "task")
    mkdirSync(unlinked, { recursive: true })
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: unlinked })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
    } finally {
        cleanupFixture(fixture)
    }
})

for (const [variable, target] of [
    ["GIT_DIR", ".git"],
    ["GIT_WORK_TREE", ""],
    ["GIT_COMMON_DIR", ".git"],
] as const) {
    test(`production resolver ignores an inherited ${variable} aimed at another repository`, async () => {
        // Arrange
        const fixture = createGitFixture()
        const value = target === ".git" ? join(fixture.second, ".git") : fixture.second
        const query = createNodeBoardRootQuery({ env: { ...fixture.env, [variable]: value } })
        try {
            // Act
            const result = await query.resolve({ directory: fixture.main })

            // Assert
            assert.deepEqual(result, { ok: true, root: fixture.main, worktree: false })
        } finally {
            cleanupFixture(fixture)
        }
    })
}

test("production resolver fails closed for a managed path without valid linkage", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const home = join(temp, "home")
    const env = isolatedGitEnv(home)
    const orphan = join(temp, "orphan")
    mkdirSync(join(orphan, ".fleet", "worktrees", "task"), { recursive: true })
    writeFileSync(join(orphan, ".fleet", "board.sqlite3"), "")
    writeFileSync(join(orphan, ".fleet", "config.json"), "{}")
    const query = createNodeBoardRootQuery({ env })
    try {
        // Act
        const result = await query.resolve({ directory: join(orphan, ".fleet", "worktrees", "task") })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "managed_without_linkage" })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver keeps an ordinary non-git location at its own directory", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const home = join(temp, "home")
    const env = isolatedGitEnv(home)
    const workspace = join(temp, "workspace")
    mkdirSync(workspace, { recursive: true })
    const query = createNodeBoardRootQuery({ env })
    try {
        // Act
        const result = await query.resolve({ directory: workspace })

        // Assert
        assert.deepEqual(result, { ok: true, root: realpathSync(workspace), worktree: false })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver resolves a symlinked location through its real path", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const home = join(temp, "home")
    const env = isolatedGitEnv(home)
    const workspace = join(temp, "workspace")
    const link = join(temp, "link")
    mkdirSync(workspace, { recursive: true })
    symlinkSync(workspace, link)
    const query = createNodeBoardRootQuery({ env })
    try {
        // Act
        const result = await query.resolve({ directory: link })

        // Assert
        assert.deepEqual(result, { ok: true, root: realpathSync(workspace), worktree: false })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver rejects a missing location", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const query = createNodeBoardRootQuery({ env: isolatedGitEnv(join(temp, "home")) })
    try {
        // Act
        const result = await query.resolve({ directory: join(temp, "missing") })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "missing_location" })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver rejects a path whose parent is not a directory", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const file = join(temp, "file")
    writeFileSync(file, "not a directory")
    const query = createNodeBoardRootQuery({ env: isolatedGitEnv(join(temp, "home")) })
    try {
        // Act
        const result = await query.resolve({ directory: join(file, "child") })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "missing_location" })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver rejects a file location as unreadable", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const file = join(temp, "file")
    writeFileSync(file, "not a directory")
    const query = createNodeBoardRootQuery({ env: isolatedGitEnv(join(temp, "home")) })
    try {
        // Act
        const result = await query.resolve({ directory: file })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "unreadable_location" })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver rejects an unreadable symlink loop", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const loop = join(temp, "loop")
    symlinkSync(loop, loop)
    const query = createNodeBoardRootQuery({ env: isolatedGitEnv(join(temp, "home")) })
    try {
        // Act
        const result = await query.resolve({ directory: loop })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "unreadable_location" })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})

test("production resolver reports a failed Git probe when Git cannot run", async () => {
    // Arrange
    const fixture = createGitFixture()
    const emptyBin = join(fixture.temp, "empty-bin")
    mkdirSync(emptyBin, { recursive: true })
    const query = createNodeBoardRootQuery({ env: { ...fixture.env, PATH: emptyBin } })
    try {
        // Act
        const result = await query.resolve({ directory: fixture.main })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "probe_failed" })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver treats a directory board path as no board", async () => {
    // Arrange
    const fixture = createGitFixture()
    rmSync(join(fixture.main, ".fleet", "board.sqlite3"))
    mkdirSync(join(fixture.main, ".fleet", "board.sqlite3"))
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: fixture.main })

        // Assert
        assert.deepEqual(result, { ok: true, root: fixture.main, worktree: false })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver reports a failed board probe for a symlink loop", async () => {
    // Arrange
    const fixture = createGitFixture()
    const board = join(fixture.main, ".fleet", "board.sqlite3")
    rmSync(board)
    symlinkSync(board, board)
    const query = createNodeBoardRootQuery({ env: fixture.env })
    try {
        // Act
        const result = await query.resolve({ directory: fixture.main })

        // Assert
        assert.deepEqual(result, { ok: false, reason: "probe_failed" })
    } finally {
        cleanupFixture(fixture)
    }
})

test("production resolver treats a non-directory .fleet entry as no board", async () => {
    // Arrange
    const temp = mkdtempSync(join(tmpdir(), "oc-fleet-board-root-"))
    const home = join(temp, "home")
    const env = isolatedGitEnv(home)
    const main = join(temp, "main")
    mkdirSync(main, { recursive: true })
    writeFileSync(join(main, "README.md"), "fixture\n")
    runGit(main, ["init", "--initial-branch=main"], env)
    runGit(main, ["add", "README.md"], env)
    runGit(main, ["-c", "commit.gpgsign=false", "commit", "-m", "fixture"], env)
    writeFileSync(join(main, ".fleet"), "not a directory")
    const query = createNodeBoardRootQuery({ env })
    try {
        // Act
        const result = await query.resolve({ directory: main })

        // Assert
        assert.deepEqual(result, { ok: true, root: realpathSync(main), worktree: false })
    } finally {
        rmSync(temp, { recursive: true, force: true })
    }
})
