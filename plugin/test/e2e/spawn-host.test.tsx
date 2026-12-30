// @vitest-environment node
import { afterAll, beforeAll, describe, expect, it } from "vitest"
import { existsSync, mkdirSync, readFileSync, realpathSync, writeFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import {
    startHost,
    startScriptedModel,
    textOf,
    type HostProfile,
    type ModelRequest,
    type Script,
    type ScriptedCall,
    type ScriptedModel,
} from "./harness/spawn-host.ts"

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

let model: ScriptedModel
let host: HostProfile
let parentID: string
let activeDuringHold: string[] = []
let children: Array<{ id: string; agent?: string; parentID?: string | null; location?: { directory: string } }> = []

const together = barrier(2)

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
        activeDuringHold = Object.keys(await host.client.session.active())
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
    const parent = await host.client.session.create({
        agent: "fleet",
        location: { directory: host.workspace },
    })
    parentID = parent.id
    await host.client.session.prompt({ sessionID: parentID, text: "SCRIPT:parent" })
    const deadline = Date.now() + HOLD_MS + 300_000
    while ((model.requests.get("parent")?.length ?? 0) <= PARENT_TURNS.length && Date.now() < deadline) {
        await new Promise((done) => setTimeout(done, 500))
    }
    children = [...(await host.client.session.list({ parentID })).data]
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
    it("finishes every scripted orchestrator turn", () => {
        expect(model.requests.get("parent")).toHaveLength(PARENT_TURNS.length + 1)
    })

    it("creates one child of the caller per accepted spawn and none for a rejected one", () => {
        expect(children.map((child) => [child.agent, child.parentID]).sort()).toEqual(
            ["fleet-architect", "fleet-reviewer", "fleet-scout", "fleet-verifier", "fleet-worker"].map((agent) => [
                agent,
                parentID,
            ]),
        )
    })

    it.each([
        ["fleet-worker", "T-0001"],
        ["fleet-reviewer", "T-0002"],
        ["fleet-verifier", "T-0001"],
        ["fleet-architect", "T-0001"],
        ["fleet-scout", "T-0001"],
    ])("places %s in the worktree of %s", (agent, id) => {
        expect(childOf(agent).location?.directory).toBe(worktree(id))
    })

    it("runs the worker shell inside its worktree", () => {
        expect(readFileSync(join(worktree("T-0001"), "spawn-proof.txt"), "utf8").trim()).toBe(
            realpathSync(worktree("T-0001")),
        )
    })

    it("keeps the reviewer role permissions on a child of an unrestricted caller", () => {
        expect(existsSync(join(worktree("T-0002"), "reviewer-proof.txt"))).toBe(false)
    })

    it.each(["child-worker", "child-reviewer"])("offers %s no delegation tool", (name) => {
        expect(toolNames(name)).not.toContain("subagent")
    })

    it("returns each child reply to the caller", () => {
        const results = parentResults().join("\n")
        for (const role of ["worker", "reviewer", "verifier", "architect", "scout"]) {
            expect(results).toContain(`reply from the ${role}`)
        }
    })

    it("reports the worker as active while its caller waits", () => {
        expect(activeDuringHold).toContain(childOf("fleet-worker").id)
    })

    it("binds the worker session to its task", () => {
        expect(parentResults().at(-1)).toContain(childOf("fleet-worker").id)
    })

    it("rejects a spawn for an unclaimed task", () => {
        expect(parentResults().join("\n")).toMatch(/not eligible for role worker|target_status_rejected/)
    })

    it("denies a raw task-agent subagent", () => {
        expect(parentResults().join("\n")).toContain("Raw subagent calls for task-bound Fleet roles are forbidden")
    })

    it("guards every session-naming input of the host subagent tool", () => {
        const subagent = firstRequest("parent").tools?.find((tool) => tool.function.name === "subagent")
        const naming = Object.keys(subagent?.function.parameters?.properties ?? {}).filter((key) =>
            /session|resume|task/i.test(key),
        )
        expect(["resume", "session", "sessionID", "session_id", "resume_session"]).toEqual(
            expect.arrayContaining(naming),
        )
    })
})
