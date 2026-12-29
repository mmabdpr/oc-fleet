import { execFile } from "node:child_process"
import { promises as fs } from "node:fs"
import { join } from "node:path"
import { createBoardRootQuery } from "./board-root.ts"
import type { BoardRootProbe, BoardRootProbeResult, BoardRootQuery, GitIdentity } from "./board-root.ts"

export interface NodeBoardRootOptions {
    /** Environment used when invoking Git; defaults to the current process environment. */
    env?: NodeJS.ProcessEnv
}

function errorCode(error: unknown): string | undefined {
    return (error as NodeJS.ErrnoException).code
}

function runGit(args: string[], env: NodeJS.ProcessEnv): Promise<string> {
    return new Promise((resolvePromise, rejectPromise) => {
        execFile("git", args, { env, encoding: "utf8" }, (error, stdout, stderr) => {
            if (error) {
                rejectPromise({ stderr })
                return
            }
            resolvePromise(stdout)
        })
    })
}

function isNotGitRepository(error: unknown): boolean {
    const stderr = (error as { stderr?: unknown }).stderr
    return /not a git repository/i.test(String(stderr))
}

function createNodeProbe(options: NodeBoardRootOptions): BoardRootProbe {
    const env: NodeJS.ProcessEnv = { ...(options.env ?? process.env), LC_ALL: "C" }
    delete env.GIT_DIR
    delete env.GIT_WORK_TREE
    delete env.GIT_COMMON_DIR

    async function realPath(path: string): Promise<BoardRootProbeResult<string>> {
        try {
            const resolved = await fs.realpath(path)
            const stats = await fs.stat(resolved)
            if (!stats.isDirectory()) {
                return { ok: false, reason: "unreadable" }
            }
            return { ok: true, value: resolved }
        } catch (error) {
            const code = errorCode(error)
            if (code === "ENOENT" || code === "ENOTDIR") {
                return { ok: false, reason: "missing" }
            }
            return { ok: false, reason: "unreadable" }
        }
    }

    async function gitIdentity(path: string): Promise<BoardRootProbeResult<GitIdentity | null>> {
        try {
            const stdout = await runGit(
                ["-C", path, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir"],
                env,
            )
            const lines = stdout.trim().split(/\r?\n/)
            return { ok: true, value: { topLevel: lines[0], commonDir: lines[1] } }
        } catch (error) {
            if (isNotGitRepository(error)) {
                return { ok: true, value: null }
            }
            return { ok: false, reason: "failed" }
        }
    }

    async function hasBoard(root: string): Promise<BoardRootProbeResult<boolean>> {
        try {
            const stats = await fs.stat(join(root, ".fleet", "board.sqlite3"))
            return { ok: true, value: stats.isFile() }
        } catch (error) {
            const code = errorCode(error)
            if (code === "ENOENT" || code === "ENOTDIR") {
                return { ok: true, value: false }
            }
            return { ok: false, reason: "failed" }
        }
    }

    return { realPath, gitIdentity, hasBoard }
}

/** Build the production board root query over the Node filesystem and Git probes. */
export function createNodeBoardRootQuery(options: NodeBoardRootOptions = {}): BoardRootQuery {
    return createBoardRootQuery(createNodeProbe(options))
}

/** Production board root query wired into the plugin server composition root. */
export const nodeBoardRootQuery: BoardRootQuery = createNodeBoardRootQuery()
