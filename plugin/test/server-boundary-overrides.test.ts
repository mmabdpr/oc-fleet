// Test kind: collaboration tests. The server receives the override scan
// through an injected port; the host agent transform is the only writer.
import assert from "node:assert/strict"
import test from "node:test"
import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { serverDeps } from "../src/server.ts"
import { harness } from "./support/server-boundary.ts"

type StatusBody = {
    ok?: boolean
    conflicts?: unknown
    roles?: Array<{ role: string; effective?: string }>
    next_step?: string
}
const CONFIG = JSON.stringify({
    agent_models: {
        fleet: "provider-x/fleet-model",
        "fleet-loop": "provider-loop/loop-model#fast",
        worker: "provider-x/worker-model",
        verifier: "provider-x/verifier-model",
        scout: "provider-x/scout-model",
    },
})
const PIN = { role: "worker" as const, model: "other/pinned", sourcePath: "/user/opencode.jsonc" }

test("a global worker pin does not change the applied worker model and is warned about", async () => {
    // Arrange / Act
    const h = await harness({
        config: CONFIG,
        overrides: { overrides: [PIN], unreadable: [] },
        pinnedAgentModels: { "fleet-worker": { providerID: "other", id: "pinned" } },
    })
    try {
        // Assert
        assert.deepEqual(h.agentModels.get("fleet-worker"), { providerID: "provider-x", id: "worker-model" })
        assert.equal(
            h.logs.warn.some((line) => line.includes("/user/opencode.jsonc") && line.includes("for worker")),
            true,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_models reports effective roles and the conflicting source file", async () => {
    // Arrange
    const h = await harness({ config: CONFIG, overrides: { overrides: [PIN], unreadable: [] } })
    try {
        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: "ses_models" })

        // Assert
        const status = JSON.parse(result.content) as StatusBody
        assert.equal(status.ok, false)
        assert.deepEqual(status.conflicts, [
            { source_path: "/user/opencode.jsonc", model: "other/pinned", role: "worker" },
        ])
        assert.equal(status.roles!.find((role) => role.role === "worker")?.effective, "provider-x/worker-model")
        assert.match(String(status.next_step), /\/user\/opencode\.jsonc/)
    } finally {
        h.runCleanup()
    }
})

test("fleet_models reports roles with no conflicts when no override exists", async () => {
    // Arrange
    const h = await harness({ config: CONFIG })
    try {
        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: "ses_models" })

        // Assert
        const status = JSON.parse(result.content) as StatusBody
        assert.deepEqual(status.conflicts, [])
        assert.equal(status.roles!.length, 5)
    } finally {
        h.runCleanup()
    }
})

test("an unreadable override file is reported at startup without a role", async () => {
    // Arrange / Act
    const h = await harness({
        config: CONFIG,
        overrides: { overrides: [], unreadable: [{ sourcePath: "/user/opencode.json", error: "bad json" }] },
    })
    try {
        // Assert
        assert.equal(
            h.logs.warn.some((line) => line.includes("/user/opencode.json") && line.includes("bad json")),
            true,
        )
    } finally {
        h.runCleanup()
    }
})

test("fleet_models still fails closed when agent_models is invalid", async () => {
    // Arrange
    const h = await harness({ config: JSON.stringify({ agent_models: { fleet: "provider-x/fleet-model" } }) })
    try {
        // Act
        const result = await h.tool("fleet_models").execute({}, { sessionID: "ses_models" })

        // Assert
        const status = JSON.parse(result.content) as StatusBody
        assert.equal(status.ok, false)
        assert.equal(status.roles, undefined)
    } finally {
        h.runCleanup()
    }
})

test("the composition root scans real user and project configuration through the filesystem port", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "fleet-overrides-"))
    writeFileSync(join(root, "opencode.json"), JSON.stringify({ agent: { "fleet-scout": { model: "p/pinned" } } }))

    // Act
    const scan = serverDeps.overrides(root)

    // Assert
    assert.equal(
        scan.overrides.some((entry) => entry.sourcePath === join(root, "opencode.json") && entry.role === "scout"),
        true,
    )
    rmSync(root, { recursive: true, force: true })
})
