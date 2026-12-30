// @vitest-environment node
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { execFileSync, spawn, type ChildProcess } from "node:child_process"
import { randomUUID } from "node:crypto"
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs"
import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http"
import type { AddressInfo } from "node:net"
import { tmpdir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import { OpenCode } from "@opencode/client"
import { createEnvironmentUiExecutionGuard } from "./harness/ui-execution-guard.ts"

const OPENCODE_CLI = "/Applications/OpenCode.app/Contents/Resources/opencode-cli"
const OPENCODE_VERSION = "2.6.1"
const REPOSITORY = resolve(dirname(fileURLToPath(import.meta.url)), "../../..")

type ModelMessage = { role: string; content?: unknown; tool_calls?: unknown[]; tool_call_id?: string }
type ModelTool = { function: { name: string; parameters?: { properties?: Record<string, unknown> } } }
type ModelRequest = { messages: ModelMessage[]; tools?: ModelTool[] }
type ScriptedCall = { name: string; arguments: Record<string, unknown> }
type ScriptedReply = { text: string } | { calls: readonly ScriptedCall[] }

/** A script answers one model turn: `step` counts the tool turns already taken. */
type Script = (step: number, request: ModelRequest) => Promise<ScriptedReply> | ScriptedReply

type ScriptedModel = {
    readonly url: string
    /** Every request made with tools, grouped by the script name in its prompt. */
    readonly requests: Map<string, ModelRequest[]>
    close(): Promise<void>
}

const SCRIPT_MARKER = /SCRIPT:([a-z-]+)/

function textOf(content: unknown): string {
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

async function startScriptedModel(scripts: Readonly<Record<string, Script>>): Promise<ScriptedModel> {
    await createEnvironmentUiExecutionGuard().assertAllowed("terminal")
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

type HostProfile = {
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
async function startHost(modelURL: string): Promise<HostProfile> {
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
    run("bash", ["install.sh", "--verify"], REPOSITORY)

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

// True external-boundary integration test: the installed OpenCode host serves
// this checkout's package export, and a scripted loopback model drives the
// orchestrator and its task agents. It runs only inside the disposable VM.

// Long enough to show the blocking spawn call outlives ordinary tool timeouts.
const HOLD_MS = 150_000
const SCENARIO_TIMEOUT_MS = 900_000

const artifacts = join(
    process.env.OC_FLEET_E2E_ARTIFACTS ??
        resolve(dirname(fileURLToPath(import.meta.url)), "../../..", "artifacts", "e2e"),
    "spawn-host",
)

const spawnCall = (id: string, role: string): ScriptedCall => ({
    name: "fleet_spawn",
    arguments: { id, role, slot: "1", brief: `SCRIPT:child-${role}` },
})
const shell = (command: string): ScriptedCall => ({ name: "shell", arguments: { command, description: "proof" } })

/** Resolves only once both children have a model request in flight. */
function barrier(parties: number) {
    let arrived = 0
    let release!: () => void
    const all = new Promise<void>((done) => {
        release = done
    })
    return async () => {
        arrived += 1
        if (arrived === parties) release()
        await Promise.race([
            all,
            new Promise((_, reject) => setTimeout(() => reject(new Error("spawns did not run concurrently")), 60_000)),
        ])
    }
}

type SessionTimes = { created: number; updated: number; busy?: number; idle?: number }
type SpawnObservation = { active: string[]; parent: SessionTimes; child: SessionTimes }

let model: ScriptedModel
let host: HostProfile
let parentID: string
let activeDuringHold: string[] = []
let overlappingRequests = false
let duringSpawn: SpawnObservation | undefined
let children: Array<{ id: string; agent?: string; parentID?: string | null; location?: { directory: string } }> = []

let together: () => Promise<void> = async () => {}

const PARENT_TURNS: ReadonlyArray<readonly ScriptedCall[]> = [
    [{ name: "fleet_init", arguments: {} }],
    [{ name: "fleet_pause", arguments: { reason: "scripted run" } }],
    ["first", "second", "unclaimed"].map((title) => ({
        name: "fleet_add",
        arguments: { title, acceptance: "proof", size: "XS", touches: [`${title}.txt`], ready: true },
    })),
    [
        { name: "fleet_claim", arguments: { id: "T-0001" } },
        { name: "fleet_claim", arguments: { id: "T-0002" } },
    ],
    [spawnCall("T-0003", "worker")],
    [{ name: "subagent", arguments: { agent: "fleet-worker", description: "raw", prompt: "raw dispatch" } }],
    [spawnCall("T-0001", "worker"), spawnCall("T-0002", "reviewer")],
    [spawnCall("T-0001", "verifier"), spawnCall("T-0001", "architect"), spawnCall("T-0001", "scout")],
    [{ name: "fleet_show", arguments: { id: "T-0001" } }],
]

const scripts: Record<string, Script> = {
    parent: (step) => (step < PARENT_TURNS.length ? { calls: PARENT_TURNS[step] } : { text: "parent done" }),
    "child-worker": async (step) => {
        if (step === 0) return { calls: [shell("pwd -P > spawn-proof.txt")] }
        await together()
        overlappingRequests = true
        activeDuringHold = Object.keys(await host.client.session.active())
        const parent = await host.client.session.get({ sessionID: parentID })
        const worker = (await host.client.session.list({ parentID })).data.find(
            (entry) => entry.agent === "fleet-worker",
        )
        if (!worker) throw new Error("no fleet-worker child during hold")
        const child = await host.client.session.get({ sessionID: worker.id })
        duringSpawn = {
            active: activeDuringHold,
            parent: { ...parent.time },
            child: { ...child.time },
        }
        await new Promise((done) => setTimeout(done, HOLD_MS))
        return { text: "reply from the worker" }
    },
    "child-reviewer": async (step) => {
        if (step === 0) {
            await together()
            return { calls: [shell("touch reviewer-proof.txt")] }
        }
        return { text: "reply from the reviewer" }
    },
    "child-verifier": () => ({ text: "reply from the verifier" }),
    "child-architect": () => ({ text: "reply from the architect" }),
    "child-scout": () => ({ text: "reply from the scout" }),
}

const worktree = (id: string) => join(host.workspace, ".fleet", "worktrees", id)
const firstRequest = (name: string): ModelRequest => {
    const request = model.requests.get(name)?.[0]
    if (!request) throw new Error(`no model request for ${name}`)
    return request
}
const toolNames = (name: string) => (firstRequest(name).tools ?? []).map((tool) => tool.function.name)
const parentResults = () =>
    (model.requests.get("parent")?.at(-1)?.messages ?? [])
        .filter((message) => message.role === "tool")
        .map((message) => textOf(message.content))
const childOf = (agent: string) => {
    const child = children.find((entry) => entry.agent === agent)
    if (!child) throw new Error(`no ${agent} child`)
    return child
}

beforeAll(async () => {
    model = await startScriptedModel(scripts)
    host = await startHost(model.url)
}, SCENARIO_TIMEOUT_MS)

afterAll(async () => {
    mkdirSync(artifacts, { recursive: true })
    writeFileSync(join(artifacts, "server.log"), host?.serverLog() ?? "")
    writeFileSync(
        join(artifacts, "model-requests.json"),
        JSON.stringify(Object.fromEntries(model?.requests ?? []), null, 2),
    )
    await host?.stop()
    await model?.close()
})

describe("task agents on the installed host", () => {
    it(
        "spawns every role in its worktree, returns replies, and keeps waiting activity visible",
        async () => {
            // Arrange: a fresh barrier and parent session on the installed host.
            together = barrier(2)
            overlappingRequests = false
            activeDuringHold = []
            const parent = await host.client.session.create({
                agent: "fleet",
                location: { directory: host.workspace },
            })
            parentID = parent.id

            // Act: drive the scripted orchestrator scenario through the host.
            await host.client.session.prompt({ sessionID: parentID, text: "SCRIPT:parent" })
            const deadline = Date.now() + HOLD_MS + 300_000
            while ((model.requests.get("parent")?.length ?? 0) <= PARENT_TURNS.length && Date.now() < deadline) {
                await new Promise((done) => setTimeout(done, 500))
            }
            children = [...(await host.client.session.list({ parentID })).data]

            // Assert: every accepted spawn finishes with its own placed child and reply.
            expect(model.requests.get("parent")).toHaveLength(PARENT_TURNS.length + 1)
            expect(children.map((child) => [child.agent, child.parentID]).sort()).toEqual(
                ["fleet-architect", "fleet-reviewer", "fleet-scout", "fleet-verifier", "fleet-worker"].map((agent) => [
                    agent,
                    parentID,
                ]),
            )
            for (const [agent, id] of [
                ["fleet-worker", "T-0001"],
                ["fleet-reviewer", "T-0002"],
                ["fleet-verifier", "T-0001"],
                ["fleet-architect", "T-0001"],
                ["fleet-scout", "T-0001"],
            ]) {
                expect(childOf(agent).location?.directory).toBe(realpathSync(worktree(id)))
            }
            expect(readFileSync(join(worktree("T-0001"), "spawn-proof.txt"), "utf8").trim()).toBe(
                realpathSync(worktree("T-0001")),
            )
            expect(existsSync(join(worktree("T-0002"), "reviewer-proof.txt"))).toBe(false)
            for (const name of ["child-worker", "child-reviewer", "child-verifier", "child-architect", "child-scout"]) {
                expect(toolNames(name)).not.toContain("subagent")
            }
            const results = parentResults().join("\n")
            for (const role of ["worker", "reviewer", "verifier", "architect", "scout"]) {
                expect(results).toContain(`reply from the ${role}`)
            }
            expect(overlappingRequests).toBe(true)
            expect(model.requests.get("child-worker")?.length).toBeGreaterThan(0)
            expect(model.requests.get("child-reviewer")?.length).toBeGreaterThan(0)
            expect(activeDuringHold).toContain(childOf("fleet-worker").id)
            const observed = duringSpawn
            expect(observed).toBeDefined()
            expect(observed?.active).toContain(childOf("fleet-worker").id)
            expect(observed?.parent.busy).toEqual(expect.any(Number))
            expect(observed?.child.busy).toEqual(expect.any(Number))
            expect(observed?.parent.busy).toBeGreaterThan(observed?.parent.idle ?? -1)
            expect(observed?.child.busy).toBeGreaterThan(observed?.child.idle ?? -1)
            expect(parentResults().at(-1)).toContain(childOf("fleet-worker").id)
            expect(results).toMatch(/not eligible for role worker|target_status_rejected/)
            expect(results).toContain("Raw subagent calls for task-bound Fleet roles are forbidden")
            const subagent = firstRequest("parent").tools?.find((tool) => tool.function.name === "subagent")
            const naming = Object.keys(subagent?.function.parameters?.properties ?? {}).filter((key) =>
                /session|resume|task/i.test(key),
            )
            expect(["resume", "session", "sessionID", "session_id", "resume_session"]).toEqual(
                expect.arrayContaining(naming),
            )
        },
        SCENARIO_TIMEOUT_MS,
    )
})
