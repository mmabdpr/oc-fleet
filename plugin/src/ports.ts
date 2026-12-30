import { spawn } from "node:child_process"
import { randomUUID } from "node:crypto"
import {
    appendFileSync,
    existsSync,
    linkSync,
    mkdirSync,
    readFileSync,
    renameSync,
    rmSync,
    statSync,
    unlinkSync,
    writeFileSync,
} from "node:fs"
import { homedir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import type { AttachmentSource, AttachmentSourceEntry } from "./attachment-capture.ts"

/** Narrow readable stream the engine client consumes. */
export interface EngineProcessStream {
    setEncoding(encoding: string): void
    on(event: "data", listener: (chunk: string) => void): void
}

/** Narrow writable stream the engine client sends requests through. */
export interface EngineProcessStdin {
    readonly writable: boolean
    write(data: string, callback?: (error?: Error | null) => void): boolean
}

/** Narrow process handle the engine client owns after spawning. */
export interface EngineProcess {
    readonly pid?: number
    readonly killed: boolean
    readonly stdin: EngineProcessStdin
    readonly stdout: EngineProcessStream
    readonly stderr: EngineProcessStream
    on(event: "error", listener: (error: Error) => void): void
    on(event: "exit", listener: (code: number | null, signal: string | null) => void): void
    kill(signal: "SIGTERM"): boolean
}

export interface EngineSpawnOptions {
    cwd: string
    env: Record<string, string | undefined>
    stdio: ["pipe", "pipe", "pipe"]
}

/** Narrow process-spawn port: start the engine and return its channels. */
export type EngineSpawn = (command: string, args: readonly string[], options: EngineSpawnOptions) => EngineProcess

/** Narrow clock port for timestamps and durations. */
export interface EngineClock {
    now(): number
}

/** Narrow identity port for unique owner tokens. */
export interface PluginIds {
    uuid(): string
}

/**
 * Narrow environment port for ambient variables, the user home directory,
 * host path composition, module-directory resolution, and file metadata reads.
 */
export interface EngineEnvironment {
    variable(name: string): string | undefined
    variables(overrides: Record<string, string>): Record<string, string | undefined>
    home(): string
    join(...segments: string[]): string
    moduleDirectory(moduleUrl: string): string
    exists(path: string): boolean
    statMtime: (path: string) => { mtimeMs: number } | null
}

/**
 * Narrow filesystem port for loading diagnostics, package manifest reads, and
 * the file-backed loop maintenance lease. It exposes only the operations those
 * adapters need, not the whole Node fs API.
 */
export interface PluginFilesystem {
    resolve(...segments: string[]): string
    join(...segments: string[]): string
    dirname(path: string): string
    exists(path: string): boolean
    /**
     * Read file metadata. `mtimeMs` is epoch milliseconds. A missing path
     * throws ENOENT so callers can treat a vanished file as absent.
     */
    stat(path: string): { size: number; mtimeMs: number }
    read(path: string | URL): string
    /** Read the raw bytes of a file; a missing path throws ENOENT. */
    readBytes(path: string): Uint8Array
    append(path: string, data: string): void
    /** Create a new file, failing with EEXIST instead of overwriting. */
    writeNew(path: string, data: string): void
    /**
     * Create the directory and any missing parent directories, like `mkdir -p`.
     * Succeeds when the directory already exists.
     */
    mkdir(path: string): void
    rename(from: string, to: string): void
    link(from: string, to: string): void
    unlink(path: string): void
    remove(path: string): void
}

/**
 * A model reference the OpenCode host accepts on session commands. The
 * provider and model identifiers are supplied by local configuration; this
 * module only carries the resolved reference.
 */
export interface SessionModel {
    readonly id: string
    readonly providerID: string
    readonly variant?: string
}

/** Structural session record the server reads from the OpenCode host. */
export interface SessionRecord {
    readonly id: string
    readonly parentID?: string | null
    readonly agent?: string | null
    readonly title?: string | null
    /** Free-form host metadata; older hosts may omit this field. */
    readonly metadata?: Readonly<Record<string, unknown>> | null
    /**
     * The model the host reports for the session, when it exposes one. Older
     * hosts may omit this field; the server then relies on the model recorded
     * when the session was created.
     */
    readonly model?: SessionModel | null
    readonly location?: { readonly directory?: string | null } | null
    readonly time: {
        readonly busy?: number | null
        readonly idle?: number | null
        readonly archived?: number
        readonly updated?: number
    }
}

/** Structural session message the loop reads for context and observation. */
export interface SessionMessage {
    readonly type: string
    /** Present on user messages; assistant messages carry `content` parts instead. */
    readonly text?: string
    readonly content?: readonly { readonly type: string; readonly text?: string }[]
    readonly error?: { readonly message?: string }
    readonly files?: readonly AttachmentSourceEntry[]
    readonly tokens?: {
        readonly input?: number
        readonly cache?: { readonly read?: number }
        readonly output?: number
        readonly reasoning?: number
    }
}

/** Structural session form summary the loop observation reports. */
export interface SessionForm {
    readonly title?: string | null
}

/** One page of session records and the opaque continuation token for the next page. */
export interface SessionListPage {
    readonly records: readonly SessionRecord[]
    /** Opaque host continuation; undefined means the host reported exhaustion. */
    readonly continuation?: string
}

export interface SessionListPageInput {
    directory: string
    archived?: boolean
    cursor?: string
    limit?: number
}

/**
 * Read-only session queries. The server reads host state through this port and
 * must not mutate it; every method returns a read model.
 */
export interface SessionQuery {
    get(sessionID: string): Promise<SessionRecord>
    list(input: { directory: string; parentID?: null; archived?: boolean }): Promise<readonly SessionRecord[]>
    /**
     * Read one page of host sessions. The SDK request field is `cursor` and the
     * SDK response field is `cursor.next`; the adapter exposes the token as an
     * opaque continuation and callers pass it back until the host reports
     * exhaustion.
     */
    listPage(input: SessionListPageInput): Promise<SessionListPage>
    context(sessionID: string): Promise<readonly SessionMessage[]>
    forms(sessionID: string): Promise<readonly SessionForm[]>
}

/**
 * Session commands and effects that change or synchronize host state. `wait`
 * returns no read model, so it belongs with the command view rather than the
 * query view.
 */
export interface SessionCommand {
    switchAgent(sessionID: string, agent: string): Promise<void>
    update(sessionID: string, changes: { title?: string; archived?: boolean }): Promise<void>
    remove(sessionID: string): Promise<void>
    /**
     * Whether the host can move a session. Callers check this before creating a
     * child that would have to be moved.
     */
    canMove(): boolean
    /** Move a live session to another directory. Rejects when the host cannot move. */
    move(sessionID: string, directory: string): Promise<void>
    compact(sessionID: string): Promise<void>
    wait(sessionID: string): Promise<void>
    create(input: { title: string; agent: string; parentID: string; model?: SessionModel }): Promise<SessionRecord>
    interrupt(sessionID: string): Promise<void>
    prompt(input: { sessionID: string; text: string; delivery: "queue" }): Promise<void>
    /**
     * Move a live session to another model in place. Returns `false` when the
     * host exposes no model retarget capability, so the caller can fall back to
     * a safe replacement instead of assuming the session changed.
     */
    retargetModel?(sessionID: string, model: SessionModel): Promise<boolean>
}

/**
 * Composition of the query and command views that the server drives. The
 * adapter returns both views from the same host at the entry point; handlers
 * that only read should depend on `SessionQuery` and handlers that only write
 * should depend on `SessionCommand`. This is a composition of two ports, not a
 * shared read/write model: the query view never mutates and the command view
 * never returns a read model.
 */
export type SessionClient = SessionQuery & SessionCommand

/**
 * Structural OpenCode session-host boundary the adapter maps onto the port.
 * The runtime host exists only inside OpenCode, so tests use a fake with this
 * shape. The session-client contract test checks that shape against the
 * installed `@opencode/plugin` SDK at typecheck time.
 */
export interface SessionHostListInput {
    directory: string
    parentID?: null
    archived?: boolean
    limit?: number
    cursor?: string
}

export interface SessionHostListPage {
    data: SessionRecord[]
    cursor?: {
        next?: string | null
    }
}

export interface SessionHost {
    get(input: { sessionID: string }): Promise<SessionRecord>
    list(input: SessionHostListInput): Promise<SessionHostListPage>
    switchAgent(input: { sessionID: string; agent: string }): Promise<void>
    update(input: { sessionID: string; title?: string; archived?: boolean }): Promise<void>
    remove(input: { sessionID: string }): Promise<void>
    context(input: { sessionID: string }): Promise<SessionMessage[]>
    form: { list(input: { sessionID: string }): Promise<SessionForm[]> }
    compact(input: { sessionID: string }): Promise<unknown>
    wait(input: { sessionID: string }): Promise<unknown>
    create(input: { title: string; agent: string; parentID: string; model?: SessionModel }): Promise<SessionRecord>
    interrupt(input: { sessionID: string }): Promise<unknown>
    prompt(input: { sessionID: string; text: string; delivery: "queue" }): Promise<unknown>
    /**
     * Optional host capability: retarget a live session's model. Hosts that do
     * not expose it leave this member undefined, and the adapter reports that
     * the operation is unsupported rather than silently keeping the old model.
     */
    setModel?: (input: { sessionID: string; model: SessionModel }) => Promise<unknown>
    /**
     * Optional host capability: move a session to another working directory.
     * Hosts that do not expose it leave this member undefined.
     */
    move?: (input: { sessionID: string; directory: string }) => Promise<unknown>
}

/** Collaborators the engine client needs from the host. */
export interface EnginePorts {
    spawn: EngineSpawn
    clock: EngineClock
    environment: EngineEnvironment
    filesystem: PluginFilesystem
}

export const nodeClock: EngineClock = {
    now: () => Date.now(),
}

export const nodeIds: PluginIds = {
    uuid: () => randomUUID(),
}

export const nodeEnvironment: EngineEnvironment = {
    variable: (name) => process.env[name],
    variables: (overrides) => ({ ...process.env, ...overrides }),
    home: () => homedir(),
    join: (...segments) => join(...segments),
    moduleDirectory: (moduleUrl) => dirname(fileURLToPath(moduleUrl)),
    exists: (path) => existsSync(path),
    statMtime: (path) => {
        try {
            return { mtimeMs: statSync(path).mtimeMs }
        } catch {
            return null
        }
    },
}

export const nodeFilesystem: PluginFilesystem = {
    resolve: (...segments) => resolve(...segments),
    join: (...segments) => join(...segments),
    dirname: (path) => dirname(path),
    exists: (path) => existsSync(path),
    stat: (path) => {
        const metadata = statSync(path)
        return { size: metadata.size, mtimeMs: metadata.mtimeMs }
    },
    read: (path) => readFileSync(path, "utf8"),
    readBytes: (path) => readFileSync(path),
    append: (path, data) => {
        appendFileSync(path, data, { encoding: "utf8", flag: "a" })
    },
    writeNew: (path, data) => {
        writeFileSync(path, data, { flag: "wx" })
    },
    mkdir: (path) => {
        mkdirSync(path, { recursive: true })
    },
    rename: (from, to) => {
        renameSync(from, to)
    },
    link: (from, to) => {
        linkSync(from, to)
    },
    unlink: (path) => {
        unlinkSync(path)
    },
    remove: (path) => {
        rmSync(path, { force: true })
    },
}

/** Adapt the OpenCode session host to the server's narrow session-client port. */
export function createSessionClient(host: SessionHost): SessionClient {
    const query: SessionQuery = {
        get: (sessionID) => host.get({ sessionID }),
        list: async (input) => (await host.list(input)).data,
        listPage: async (input) => {
            const response = await host.list(input)
            return {
                records: response.data,
                continuation: response.cursor?.next ?? undefined,
            }
        },
        context: (sessionID) => host.context({ sessionID }),
        forms: (sessionID) => host.form.list({ sessionID }),
    }
    const command: SessionCommand = {
        switchAgent: (sessionID, agent) => host.switchAgent({ sessionID, agent }),
        update: (sessionID, changes) => host.update({ sessionID, ...changes }),
        remove: (sessionID) => host.remove({ sessionID }),
        canMove: () => typeof host.move === "function",
        move: async (sessionID, directory) => {
            if (typeof host.move !== "function") {
                throw new Error("session host does not support move")
            }
            await host.move({ sessionID, directory })
        },
        compact: async (sessionID) => {
            await host.compact({ sessionID })
        },
        wait: async (sessionID) => {
            await host.wait({ sessionID })
        },
        create: (input) => host.create(input),
        interrupt: async (sessionID) => {
            await host.interrupt({ sessionID })
        },
        prompt: async (input) => {
            await host.prompt(input)
        },
        retargetModel: async (sessionID, model) => {
            const setModel = host.setModel
            if (typeof setModel !== "function") {
                return false
            }
            await setModel({ sessionID, model })
            return true
        },
    }
    return { ...query, ...command }
}

/**
 * Adapt the current session's user-message attachments to the narrow
 * attachment-source read port. Only `session.context` is read; non-user
 * messages are ignored and URI paths are never opened.
 */
export function createSessionAttachmentSource(
    query: Pick<SessionQuery, "context">,
    sessionID: string,
): AttachmentSource {
    return {
        async read() {
            const messages = await query.context(sessionID)
            const entries: AttachmentSourceEntry[] = []
            for (const message of messages) {
                if (message.type !== "user") {
                    continue
                }
                for (const file of message.files ?? []) {
                    entries.push(file)
                }
            }
            return entries
        },
    }
}

export function nodeSpawn(command: string, args: readonly string[], options: EngineSpawnOptions): EngineProcess {
    return spawn(command, [...args], {
        cwd: options.cwd,
        env: options.env,
        stdio: options.stdio,
    })
}

/** Real host adapters, composed at the entry point. */
export const nodeEnginePorts: EnginePorts = {
    spawn: nodeSpawn,
    clock: nodeClock,
    environment: nodeEnvironment,
    filesystem: nodeFilesystem,
}
