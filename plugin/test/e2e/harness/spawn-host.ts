/**
 * Installed-host harness for task-agent spawning. It installs this checkout
 * into an isolated profile, serves it with the provisioned OpenCode build, and
 * drives sessions from a scripted model on the loopback interface. It refuses
 * to launch anything outside the attested disposable VM.
 */

import { execFileSync, spawn, type ChildProcess } from "node:child_process"
import { randomUUID } from "node:crypto"
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http"
import type { AddressInfo } from "node:net"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { OpenCode } from "@opencode/client"
import { createEnvironmentUiExecutionGuard } from "./ui-execution-guard.ts"

export const OPENCODE_CLI = "/Applications/OpenCode.app/Contents/Resources/opencode-cli"
export const OPENCODE_VERSION = "2.6.1"
const REPOSITORY = resolve(dirname(fileURLToPath(import.meta.url)), "../../../..")

export type ModelMessage = { role: string; content?: unknown; tool_calls?: unknown[]; tool_call_id?: string }
export type ModelTool = { function: { name: string; parameters?: { properties?: Record<string, unknown> } } }
export type ModelRequest = { messages: ModelMessage[]; tools?: ModelTool[] }
export type ScriptedCall = { name: string; arguments: Record<string, unknown> }
export type ScriptedReply = { text: string } | { calls: readonly ScriptedCall[] }

/** A script answers one model turn: `step` counts the tool turns already taken. */
export type Script = (step: number, request: ModelRequest) => Promise<ScriptedReply> | ScriptedReply

export type ScriptedModel = {
    readonly url: string
    /** Every request made with tools, grouped by the script name in its prompt. */
    readonly requests: Map<string, ModelRequest[]>
    close(): Promise<void>
}

const SCRIPT_MARKER = /SCRIPT:([a-z-]+)/

export function textOf(content: unknown): string {
    if (typeof content === "string") return content
    if (!Array.isArray(content)) return ""
    return content.map((part) => (part as { text?: string }).text ?? "").join("\n")
}

function scriptName(request: ModelRequest): string | undefined {
    for (const message of request.messages) {
        if (message.role !== "user") continue
        const match = SCRIPT_MARKER.exec(textOf(message.content))
        if (match) return match[1]
    }
    return undefined
}

async function readBody(request: IncomingMessage): Promise<string> {
    const chunks: Buffer[] = []
    for await (const chunk of request) chunks.push(chunk as Buffer)
    return Buffer.concat(chunks).toString("utf8")
}

function writeStream(response: ServerResponse, reply: ScriptedReply): void {
    const chunk = (delta: unknown, finish: string | null) =>
        `data: ${JSON.stringify({
            id: "scripted",
            object: "chat.completion.chunk",
            created: 0,
            model: "scripted",
            choices: [{ index: 0, delta, finish_reason: finish }],
        })}\n\n`
    const delta =
        "text" in reply
            ? { role: "assistant", content: reply.text }
            : {
                  role: "assistant",
                  tool_calls: reply.calls.map((call, index) => ({
                      index,
                      id: `call_${randomUUID()}`,
                      type: "function",
                      function: { name: call.name, arguments: JSON.stringify(call.arguments) },
                  })),
              }
    response.write(chunk(delta, null))
    response.write(chunk({}, "text" in reply ? "stop" : "tool_calls"))
    response.end("data: [DONE]\n\n")
}

export async function startScriptedModel(scripts: Readonly<Record<string, Script>>): Promise<ScriptedModel> {
    const requests = new Map<string, ModelRequest[]>()
    const server: Server = createServer((incoming, response) => {
        void (async () => {
            const body = JSON.parse(await readBody(incoming)) as ModelRequest
            const name = scriptName(body)
            const script = name === undefined ? undefined : scripts[name]
            response.writeHead(200, { "content-type": "text/event-stream" })
            // Title and summary requests carry no tools and are not scripted.
            if (name === undefined || script === undefined || !body.tools?.length) {
                writeStream(response, { text: "ok" })
                return
            }
            requests.set(name, [...(requests.get(name) ?? []), body])
            const step = body.messages.filter((message) => message.tool_calls?.length).length
            writeStream(response, await script(step, body))
        })().catch((error: unknown) => {
            response.destroy(error instanceof Error ? error : new Error(String(error)))
        })
    })
    await new Promise<void>((done) => server.listen(0, "127.0.0.1", done))
    const { port } = server.address() as AddressInfo
    return {
        url: `http://127.0.0.1:${port}/v1`,
        requests,
        close: () =>
            new Promise<void>((done) => {
                server.closeAllConnections()
                server.close(() => done())
            }),
    }
}

export type HostProfile = {
    /** The workspace path as the operating system handed it out, unresolved. */
    readonly workspace: string
    readonly client: ReturnType<typeof OpenCode.make>
    serverLog(): string
    stop(): Promise<void>
}

async function waitForEndpoint(child: ChildProcess, log: () => string): Promise<string> {
    for (let attempt = 0; attempt < 600; attempt += 1) {
        const match = /server listening on (http:\/\/127\.0\.0\.1:\d+)/.exec(log())
        if (match) return match[1]
        if (child.exitCode !== null) break
        await new Promise((done) => setTimeout(done, 100))
    }
    throw new Error(`OpenCode did not start listening:\n${log()}`)
}

/** Install this checkout into a fresh profile and serve a generic workspace with it. */
export async function startHost(modelURL: string): Promise<HostProfile> {
    await createEnvironmentUiExecutionGuard().assertAllowed("terminal")
    const version = readFileSync(`${OPENCODE_CLI}.version`, "utf8").trim()
    if (version !== OPENCODE_VERSION) {
        throw new Error(`expected provisioned OpenCode ${OPENCODE_VERSION}, found ${version}`)
    }

    const root = mkdtempSync(join(tmpdir(), "spawn-host-"))
    const workspace = join(root, "workspace")
    const config = join(root, "config", "opencode")
    const environment: NodeJS.ProcessEnv = {
        ...process.env,
        HOME: join(root, "home"),
        XDG_CONFIG_HOME: join(root, "config"),
        XDG_DATA_HOME: join(root, "data"),
        XDG_STATE_HOME: join(root, "state"),
        XDG_CACHE_HOME: join(root, "cache"),
        NUGET_PACKAGES: process.env.NUGET_PACKAGES ?? join(process.env.HOME ?? root, ".nuget", "packages"),
        GIT_CONFIG_NOSYSTEM: "1",
        GIT_CONFIG_GLOBAL: join(root, "gitconfig"),
        OPENCODE_DISABLE_MODELS_FETCH: "1",
        OPENCODE_SERVER_PASSWORD: randomUUID(),
    }
    delete environment.OPENCODE_CONFIG_DIR
    delete environment.NODE_OPTIONS
    for (const directory of [workspace, config, environment.HOME as string]) {
        mkdirSync(directory, { recursive: true })
    }
    writeFileSync(
        join(root, "gitconfig"),
        "[user]\n\tname = Spawn Host\n\temail = spawn-host@example.invalid\n[commit]\n\tgpgsign = false\n",
    )
    writeFileSync(
        join(config, "opencode.json"),
        JSON.stringify({
            $schema: "https://opencode.ai/config.json",
            model: "scripted/scripted",
            plugins: [{ package: "./plugins/oc-fleet" }],
            providers: {
                scripted: {
                    package: "@opencode/ai/providers/openai-compatible",
                    settings: { baseURL: modelURL, apiKey: "scripted" },
                    models: { scripted: { name: "Scripted", limit: { context: 200000, output: 8000 } } },
                },
            },
        }),
    )
    const run = (command: string, args: string[], cwd: string) =>
        execFileSync(command, args, { cwd, env: environment, stdio: "pipe" })
    run("git", ["init", "--quiet", "--initial-branch=main"], workspace)
    writeFileSync(join(workspace, "README.md"), "# Generic workspace\n")
    run("git", ["add", "README.md"], workspace)
    run("git", ["commit", "--quiet", "-m", "Initial workspace"], workspace)
    run("bash", ["install.sh"], REPOSITORY)

    let output = ""
    const server = spawn(OPENCODE_CLI, ["serve", "--hostname", "127.0.0.1", "--port", "0"], {
        cwd: workspace,
        env: environment,
        detached: true,
        stdio: ["ignore", "pipe", "pipe"],
    })
    for (const stream of [server.stdout, server.stderr]) {
        stream?.on("data", (chunk: Buffer) => {
            output += chunk.toString("utf8")
        })
    }
    const stop = async () => {
        if (server.pid !== undefined && server.exitCode === null) {
            const exited = new Promise((done) => server.once("exit", done))
            process.kill(-server.pid, "SIGTERM")
            const timer = setTimeout(() => process.kill(-(server.pid as number), "SIGKILL"), 10_000)
            await exited
            clearTimeout(timer)
        }
        rmSync(root, { recursive: true, force: true })
    }
    try {
        const baseUrl = await waitForEndpoint(server, () => output)
        const authorization = Buffer.from(`opencode:${environment.OPENCODE_SERVER_PASSWORD}`).toString("base64")
        const client = OpenCode.make({ baseUrl, headers: { authorization: `Basic ${authorization}` } })
        return { workspace, client, serverLog: () => output, stop }
    } catch (error) {
        await stop()
        throw error
    }
}
