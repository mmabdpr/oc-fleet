import { spawn } from "node:child_process"
import { existsSync, statSync } from "node:fs"
import { homedir } from "node:os"
import { dirname, join } from "node:path"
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

/** Collaborators the engine client needs from the host. */
export type EnginePorts = {
    spawn: EngineSpawn
    clock: EngineClock
    environment: EngineEnvironment
}

export const nodeClock: EngineClock = {
    now: () => Date.now(),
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
}
