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

/** Narrow readable stream the engine client consumes. */
export type EngineProcessStream = {
    setEncoding(encoding: string): void
    on(event: "data", listener: (chunk: string) => void): void
}

/** Narrow writable stream the engine client sends requests through. */
export type EngineProcessStdin = {
    readonly writable: boolean
    write(data: string, callback?: (error?: Error | null) => void): boolean
}

/** Narrow process handle the engine client owns after spawning. */
export type EngineProcess = {
    readonly pid?: number
    readonly killed: boolean
    readonly stdin: EngineProcessStdin
    readonly stdout: EngineProcessStream
    readonly stderr: EngineProcessStream
    on(event: "error", listener: (error: Error) => void): void
    on(event: "exit", listener: (code: number | null, signal: string | null) => void): void
    kill(signal: "SIGTERM"): boolean
}

export type EngineSpawnOptions = {
    cwd: string
    env: Record<string, string | undefined>
    stdio: ["pipe", "pipe", "pipe"]
}

/** Narrow process-spawn port: start the engine and return its channels. */
export type EngineSpawn = (command: string, args: readonly string[], options: EngineSpawnOptions) => EngineProcess

/** Narrow clock port for timestamps and durations. */
export type EngineClock = {
    now(): number
}

/** Narrow identity port for unique owner tokens. */
export type PluginIds = {
    uuid(): string
}

/**
 * Narrow environment port for ambient variables, the user home directory,
 * host path composition, module-directory resolution, and file metadata reads.
 */
export type EngineEnvironment = {
    variable(name: string): string | undefined
    variables(overrides: Record<string, string>): Record<string, string | undefined>
    home(): string
    join(...segments: string[]): string
    moduleDirectory(moduleUrl: string): string
    exists(path: string): boolean
    statMtime(path: string): { mtimeMs: number } | null
}

/**
 * Narrow filesystem port for loading diagnostics, package manifest reads, and
 * the file-backed loop maintenance lease. It exposes only the operations those
 * adapters need, not the whole Node fs API.
 */
export type PluginFilesystem = {
    resolve(...segments: string[]): string
    join(...segments: string[]): string
    dirname(path: string): string
    exists(path: string): boolean
    stat(path: string): { size: number; mtimeMs: number }
    read(path: string | URL): string
    append(path: string, data: string): void
    /** Create a new file, failing with EEXIST instead of overwriting. */
    writeNew(path: string, data: string): void
    mkdir(path: string): void
    rename(from: string, to: string): void
    link(from: string, to: string): void
    unlink(path: string): void
    remove(path: string): void
}

/** Structural session record the server reads from the OpenCode host. */
export type SessionRecord = {
    readonly id: string
    readonly parentID?: string | null
    readonly agent?: string | null
    readonly title?: string | null
    readonly location?: { readonly directory?: string | null } | null
    readonly time: {
        readonly busy?: number | null
        readonly idle?: number | null
        readonly archived?: number
        readonly updated?: number
    }
}

/** Structural session message the loop reads for context and observation. */
export type SessionMessage = {
    readonly type: string
    readonly text: string
    readonly tokens?: {
        readonly input?: number
        readonly cache?: { readonly read?: number }
        readonly output?: number
        readonly reasoning?: number
    }
}

/** Structural session form summary the loop observation reports. */
export type SessionForm = {
    readonly title?: string | null
}

/** Narrow session-client port for the OpenCode session effects the server drives. */
export type SessionClient = {
    get(sessionID: string): Promise<SessionRecord>
    list(input: { directory: string; parentID?: null; archived?: boolean }): Promise<readonly SessionRecord[]>
    switchAgent(sessionID: string, agent: string): Promise<void>
    update(sessionID: string, changes: { title?: string; archived?: boolean }): Promise<void>
    remove(sessionID: string): Promise<void>
    context(sessionID: string): Promise<readonly SessionMessage[]>
    forms(sessionID: string): Promise<readonly SessionForm[]>
    compact(sessionID: string): Promise<void>
    wait(sessionID: string): Promise<void>
    create(input: { title: string; agent: string; parentID: string }): Promise<SessionRecord>
    interrupt(sessionID: string): Promise<void>
    prompt(input: { sessionID: string; text: string; delivery: "queue" }): Promise<void>
}

/** Narrow OpenCode session host surface the real adapter maps onto the port. */
export type SessionHost = {
    get(input: { sessionID: string }): Promise<SessionRecord>
    list(input: { directory: string; parentID?: null; archived?: boolean }): Promise<{ data: SessionRecord[] }>
    switchAgent(input: { sessionID: string; agent: string }): Promise<void>
    update(input: { sessionID: string; title?: string; archived?: boolean }): Promise<void>
    remove(input: { sessionID: string }): Promise<void>
    context(input: { sessionID: string }): Promise<SessionMessage[]>
    form: { list(input: { sessionID: string }): Promise<SessionForm[]> }
    compact(input: { sessionID: string }): Promise<void>
    wait(input: { sessionID: string }): Promise<unknown>
    create(input: { title: string; agent: string; parentID: string }): Promise<SessionRecord>
    interrupt(input: { sessionID: string }): Promise<void>
    prompt(input: { sessionID: string; text: string; delivery: "queue" }): Promise<unknown>
}

/** Collaborators the engine client needs from the host. */
export type EnginePorts = {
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
    append: (path, data) => appendFileSync(path, data, { encoding: "utf8", flag: "a" }),
    writeNew: (path, data) => writeFileSync(path, data, { flag: "wx" }),
    mkdir: (path) => mkdirSync(path, { recursive: true }),
    rename: (from, to) => renameSync(from, to),
    link: (from, to) => linkSync(from, to),
    unlink: (path) => unlinkSync(path),
    remove: (path) => rmSync(path, { force: true }),
}

/** Adapt the OpenCode session host to the server's narrow session-client port. */
export function createSessionClient(host: SessionHost): SessionClient {
    return {
        get: (sessionID) => host.get({ sessionID }),
        list: async (input) => (await host.list(input)).data,
        switchAgent: (sessionID, agent) => host.switchAgent({ sessionID, agent }),
        update: (sessionID, changes) => host.update({ sessionID, ...changes }),
        remove: (sessionID) => host.remove({ sessionID }),
        context: (sessionID) => host.context({ sessionID }),
        forms: (sessionID) => host.form.list({ sessionID }),
        compact: (sessionID) => host.compact({ sessionID }),
        wait: async (sessionID) => {
            await host.wait({ sessionID })
        },
        create: (input) => host.create(input),
        interrupt: (sessionID) => host.interrupt({ sessionID }),
        prompt: async (input) => {
            await host.prompt(input)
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
