import assert from "node:assert/strict"
import test from "node:test"
import {
    FLEET_COMMANDS,
    SYNC_CONFIG_FIELDS,
    SYNC_MAPPING_KEYS,
    TASK_COMMANDS,
    commandsForSurface,
    syncMenu,
    type ActionApi,
} from "../src/ui-actions.ts"
import { TASK_DETAIL_SECTIONS, detailSectionIds, renderTaskDetail } from "../src/ui-model.ts"
import { uiActionRecord, type SyncPlan, type SyncStatus } from "../src/tui-types.ts"
import { validatePluginLogRecord } from "../src/plugin-log.ts"

// @opencode/plugin does not expose a public TUI render harness in this package.
// These tests exercise the shared command registry and render model used by both
// surfaces; `npm run test:jsx` exercises the rendered flows separately.

test("every fleet command is registered for both surfaces", () => {
    const gui = commandsForSurface("gui").map((command) => command.id)
    const tui = commandsForSurface("tui").map((command) => command.id)
    const all = FLEET_COMMANDS.map((command) => command.id)

    assert.deepEqual(gui, tui)
    assert.deepEqual(gui, all)
    for (const command of FLEET_COMMANDS) {
        assert.equal(command.surfaces.includes("gui"), true, `${command.id} missing GUI`)
        assert.equal(command.surfaces.includes("tui"), true, `${command.id} missing TUI`)
    }
})

test("all task commands are represented by the shared registry", () => {
    for (const command of TASK_COMMANDS) {
        assert.ok(command.taskAction)
        assert.equal(command.group, "task")
        assert.deepEqual(command.surfaces, ["gui", "tui"])
        assert.ok(command.args.length > 0)
    }
})

test("sync exposes every config and mapping field to both surfaces", () => {
    assert.deepEqual(
        [...SYNC_CONFIG_FIELDS],
        ["provider", "mode", "board", "mapping", "import_new", "export_new", "close_remote_on_done", "conflict_policy"],
    )
    assert.deepEqual([...SYNC_MAPPING_KEYS], ["backlog", "ready", "doing", "review", "blocked", "done"])

    const sync = FLEET_COMMANDS.find((command) => command.id === "sync")
    assert.ok(sync)
    assert.deepEqual(sync.surfaces, ["gui", "tui"])
    assert.equal(
        commandsForSurface("gui").some((command) => command.id === "sync"),
        true,
    )
    assert.equal(
        commandsForSurface("tui").some((command) => command.id === "sync"),
        true,
    )
})

test("the Fleet registry has no stale classify or external-tool action", () => {
    const ids = FLEET_COMMANDS.map((command) => command.id.toLowerCase())
    assert.equal(ids.includes("classify"), false)
    assert.equal(ids.includes("tool"), false)
    assert.equal(
        ids.some((id) => id.includes("external")),
        false,
    )
})

test("every shared task detail section is addressable", () => {
    const task = {
        id: "T-0042",
        title: "Parity detail",
        status: "review",
        priority: 25,
        size: "M",
        risk: "risky",
        body: "Body text",
        acceptance: "Acceptance text",
        checkpoint: "Checkpoint text",
        blocked_reason: "Waiting on input",
        deps: ["T-0002"],
        children: [{ id: "T-0043", title: "Child", status: "ready" }],
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        attempts: 2,
        reviews: [{ verdict: "APPROVE", model_family: "secondary", summary: "ok", at: "2026-01-02T00:00:00Z" }],
        verifications: [{ status: "PASS", evidence: "npm test", at: "2026-01-02T00:00:00Z" }],
        delivery: { pull_request_number: 7, checks_passing: 2, checks_total: 2, merged: false },
        sync_reference: "#24",
        events: [{ kind: "review", actor: "secondary", at: "2026-01-02T00:00:00Z" }],
    }

    assert.deepEqual(
        detailSectionIds(task),
        TASK_DETAIL_SECTIONS.map((section) => section.id),
    )

    const lines = renderTaskDetail(task)
    assert.deepEqual(lines.slice(0, 2), ["T-0042 · Parity detail", "review · P25 · M/risky"])
    for (const section of TASK_DETAIL_SECTIONS) {
        if (section.id === "metadata" || section.id === "dependencies" || section.id === "children") continue
        assert.ok(lines.includes(`## ${section.title}`), `${section.title} missing from render model`)
    }
})

test("the shared sync menu drives every sync option into sync_plan", async () => {
    const status: SyncStatus = {
        config_exists: true,
        config: {
            schema: 1,
            enabled: false,
            provider: "github",
            mode: "bidirectional",
            board: { owner: "acme", repo: "widgets", number: 4, name: "Delivery" },
            mapping: {
                backlog: "Todo",
                ready: "Ready",
                doing: "In Progress",
                review: "Review",
                blocked: "Blocked",
                done: "Done",
            },
            import_new: true,
            export_new: false,
            close_remote_on_done: false,
            conflict_policy: "skip",
        },
        state: { schema: 1, conflicts: 0 },
        link_count: 0,
        by_status: {},
    }
    const plan: SyncPlan = {
        provider: "github",
        board: {
            provider: "github",
            exists: true,
            owner: "acme",
            repo: "widgets",
            number: 4,
            used_issues_fallback: false,
        },
        enabled: false,
        discovered: true,
        mode: "bidirectional",
        remote_count: 0,
        linked_count: 0,
        actions: [],
        warnings: [],
        requires_confirmation: true,
    }

    const prompts: string[] = []
    const calls: Array<{ method: string; params?: Record<string, unknown> }> = []
    const selections = ["github", "bidirectional", true, false, false, "skip"]
    const promptValues = [
        "acme",
        "widgets",
        "4",
        "Delivery",
        "Todo",
        "Ready",
        "In Progress",
        "Review",
        "Blocked",
        "Done",
    ]
    let selection = 0
    let prompt = 0

    const api: ActionApi = {
        root: "/tmp/parity",
        async call(method, params) {
            calls.push({ method, params })
            if (method === "sync_status") return status
            if (method === "sync_plan") return plan
            return undefined
        },
        async alert() {},
        async confirm() {
            return true
        },
        async prompt(title) {
            prompts.push(title)
            return promptValues[prompt++] ?? ""
        },
        async select<T>(title: string, options: readonly { value: T }[]): Promise<T | undefined> {
            prompts.push(title)
            const value = selections[selection++] as T | undefined
            return options.some((option) => option.value === value) ? value : undefined
        },
        toast() {},
    }

    await syncMenu(api, undefined, "plan")

    const request = calls.find((call) => call.method === "sync_plan")
    assert.ok(request?.params)
    assert.deepEqual(Object.keys(request.params).sort(), [
        "board",
        "close_remote_on_done",
        "conflict_policy",
        "export_new",
        "import_new",
        "mapping",
        "mode",
        "provider",
    ])
    assert.deepEqual(request.params.board, {
        owner: "acme",
        repo: "widgets",
        number: 4,
        name: "Delivery",
    })
    assert.deepEqual(request.params.mapping, status.config.mapping)
    assert.equal(request.params.import_new, true)
    assert.equal(request.params.export_new, false)
    assert.equal(request.params.close_remote_on_done, false)
    assert.equal(request.params.conflict_policy, "skip")
    for (const key of SYNC_MAPPING_KEYS) {
        assert.ok(prompts.includes(`Mapping: ${key}`), `missing ${key} mapping prompt`)
    }
})

// Test kind: contract test pinning shared GUI and TUI command ids to catalog-valid action records.
test("every shared command action maps to a valid catalog action record", () => {
    // Arrange
    const ids = commandsForSurface("gui").map((command) => command.id)
    const tuiIds = commandsForSurface("tui").map((command) => command.id)

    // Act
    const records = ids.map((id) => uiActionRecord(id))

    // Assert
    assert.deepEqual(ids, tuiIds)
    for (const record of records) {
        assert.ok(validatePluginLogRecord(record))
    }
})
