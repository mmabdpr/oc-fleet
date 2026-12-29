import assert from "node:assert/strict"
import test from "node:test"
import type { BoardTask, Postmortem, ProjectRule, SyncPlan, SyncStatus } from "../src/tui-types.ts"
import {
    attachmentFailure,
    availableTaskActions,
    chooseFleetCommand,
    chooseTaskAction,
    maintenanceMenu,
    quotaLine,
    reviewRateLine,
    rulesMenu,
    runTaskAction,
    syncMenu,
    syncStatusLine,
    taskCommandsForTask,
    type ActionApi,
    type FleetSurface,
    type SelectOption,
    type TaskAction,
    actionFailure,
} from "../src/ui-actions.ts"

// State-based unit and collaboration tests: every test drives the exported
// command/action functions through a fake ActionApi and asserts the board calls
// and user-facing messages. No process, filesystem, git, or network boundary is
// involved.
function task(overrides: Partial<BoardTask> = {}): BoardTask {
    return {
        id: "T-0010",
        title: "Coverage target",
        status: "ready",
        touches: ["plugin/src/ui-actions.ts"],
        size: "M",
        risk: "standard",
        priority: 60,
        review_count: 1,
        verify_required: false,
        attempts: 1,
        block_count: 0,
        iteration: 1,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-02T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        ...overrides,
    }
}

type CallRecord = { method: string; params?: Record<string, unknown> }
type ToastRecord = { message: string; variant?: "info" | "success" | "warning" | "error" }
type AlertRecord = { title: string; message: string }
type PromptRecord = {
    title: string
    options?: { description?: string; placeholder?: string; value?: string }
}
type SelectRecord = {
    title: string
    values: unknown[]
    options: Array<{ value: unknown; title: string }>
    current?: unknown
}
type ConfirmRecord = {
    title: string
    message: string
    options?: { yes?: string; no?: string }
    result: boolean | undefined
}

type FakeOptions = {
    root?: string
    prompts?: Array<string | undefined>
    selects?: Array<unknown>
    confirms?: Array<boolean | undefined>
    call?: (method: string, params?: Record<string, unknown>) => unknown
}

function fakeApi(options: FakeOptions = {}) {
    const calls: CallRecord[] = []
    const toasts: ToastRecord[] = []
    const alerts: AlertRecord[] = []
    const prompts: PromptRecord[] = []
    const selectRecords: SelectRecord[] = []
    const confirms: ConfirmRecord[] = []
    let promptIndex = 0
    let selectIndex = 0
    let confirmIndex = 0

    const api: ActionApi = {
        root: options.root ?? "/fake/repo",
        async call(method, params) {
            calls.push({ method, params })
            return options.call?.(method, params)
        },
        async alert(title, message) {
            alerts.push({ title, message })
        },
        async confirm(title, message, confirmOptions) {
            const result = options.confirms?.[confirmIndex++]
            confirms.push({ title, message, options: confirmOptions, result })
            return result
        },
        async prompt(title, promptOptions) {
            prompts.push({ title, options: promptOptions })
            return options.prompts?.[promptIndex++]
        },
        async select<T>(title: string, selectOptions: readonly SelectOption<T>[], current?: T): Promise<T | undefined> {
            selectRecords.push({
                title,
                values: selectOptions.map((item) => item.value),
                options: selectOptions.map((item) => ({ value: item.value, title: item.title })),
                current,
            })
            return options.selects?.[selectIndex++] as T | undefined
        },
        toast(message, variant) {
            toasts.push({ message, variant })
        },
    }

    return { api, calls, toasts, alerts, prompts, selectRecords, confirms }
}

const rule: ProjectRule = {
    id: "R-0001",
    title: "Coverage floor",
    text: "Reach 100%",
    kind: "requirement",
    severity: "must",
    enforcement: "review",
    scope: [],
    source: "user",
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-01T00:00:00Z",
    active: true,
}

const postmortem: Postmortem = {
    id: "PM-0001",
    title: "Outage",
    summary: "Summary",
    impact: "Impact",
    root_cause: "Cause",
    detection: "Detection",
    resolution: "Resolution",
    prevention: "Prevention",
    severity: "major",
    status: "open",
    rule_ids: ["R-0001"],
    gate_task_ids: ["T-0001"],
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-01T00:00:00Z",
}

const rulesResponse = { count: 1, rules: [rule], markdown: "# Rules" }
const postmortemsResponse = { count: 1, postmortems: [postmortem], markdown: "# Postmortems" }

function syncStatus(
    overrides: Partial<SyncStatus["config"]> = {},
    state: Partial<SyncStatus["state"]> = {},
): SyncStatus {
    return {
        config_exists: true,
        config: {
            schema: 1,
            enabled: false,
            provider: "github",
            mode: "bidirectional",
            board: { owner: "acme", repo: "widgets", number: 4, name: "Delivery" },
            mapping: {
                backlog: "Todo",
                ready: "Todo",
                doing: "In Progress",
                review: "In Review",
                blocked: "Blocked",
                done: "Done",
            },
            import_new: true,
            export_new: false,
            close_remote_on_done: false,
            conflict_policy: "skip",
            ...overrides,
        },
        state: { schema: 1, conflicts: 0, ...state },
        link_count: 0,
        by_status: {},
    }
}

function syncPlan(overrides: Partial<SyncPlan> = {}): SyncPlan {
    return {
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
        remote_count: 2,
        linked_count: 1,
        actions: [],
        warnings: [],
        requires_confirmation: true,
        ...overrides,
    }
}

test("availableTaskActions follows status, terminal, archive, and delivery guards", () => {
    assert.deepEqual(availableTaskActions(), [])

    assert.deepEqual(availableTaskActions(task({ archived_at: "2026-01-03T00:00:00Z" })), ["show", "restore", "rules"])

    const backlog = availableTaskActions(task({ status: "backlog" }))
    assert.ok(backlog.includes("claim"))
    assert.equal(backlog.includes("submit"), false)

    const ready = availableTaskActions(task({ status: "ready" }))
    assert.ok(ready.includes("claim"))

    const doing = availableTaskActions(task({ status: "doing" }))
    assert.ok(doing.includes("attach"))
    assert.ok(doing.includes("checkpoint"))
    assert.ok(doing.includes("handoff"))
    assert.ok(doing.includes("submit"))
    assert.equal(doing.includes("claim"), false)

    const review = availableTaskActions(task({ status: "review" }))
    assert.ok(review.includes("review"))
    assert.ok(review.includes("verify"))
    assert.ok(review.includes("finish"))
    assert.ok(review.includes("deliver"))

    const blocked = availableTaskActions(task({ status: "blocked" }))
    assert.ok(blocked.includes("unblock"))
    assert.ok(blocked.includes("retry"))
    assert.equal(blocked.includes("block"), false)

    const running = availableTaskActions(task({ status: "custom" }))
    assert.ok(running.includes("block"))
    assert.ok(running.includes("cancel"))

    const done = availableTaskActions(task({ status: "done" }))
    assert.ok(done.includes("archive"))
    assert.equal(done.includes("claim"), false)

    const cancelled = availableTaskActions(task({ status: "cancelled" }))
    assert.ok(cancelled.includes("archive"))

    const delivered = availableTaskActions(
        task({ status: "review", delivery: { pull_request_number: 9, merged: false } }),
    )
    assert.ok(delivered.includes("delivery"))
    assert.ok(delivered.includes("delivery_review"))
    assert.ok(delivered.includes("merge"))

    const merged = availableTaskActions(task({ status: "review", delivery: { pull_request_number: 9, merged: true } }))
    assert.ok(merged.includes("delivery"))
    assert.equal(merged.includes("merge"), false)
})

test("taskCommandsForTask and chooseTaskAction expose only available actions", async () => {
    assert.deepEqual(taskCommandsForTask(), [])

    const commands = taskCommandsForTask(task({ status: "doing" }))
    assert.deepEqual(
        commands.map((command) => command.taskAction),
        ["show", "attach", "checkpoint", "handoff", "submit", "refine", "dep", "block", "cancel", "rules"],
    )

    const { api, selectRecords } = fakeApi()
    assert.equal(await chooseTaskAction(api), undefined)
    assert.equal(selectRecords.length, 0)

    const scripted = fakeApi({ selects: ["show"] })
    assert.equal(await chooseTaskAction(scripted.api, task({ status: "ready" })), "show")
    assert.equal(scripted.selectRecords[0].title, "T-0010 · Coverage target")
    assert.equal(scripted.selectRecords[0].current, "show")
})

test("chooseFleetCommand routes every group and guards missing task and group", async () => {
    const invalid = fakeApi()
    await chooseFleetCommand(invalid.api, undefined, "invalid" as FleetSurface)
    assert.equal(invalid.selectRecords.length, 0)

    const noGroup = fakeApi({ selects: [undefined] })
    await chooseFleetCommand(noGroup.api, task(), "tui")
    assert.equal(noGroup.selectRecords[0].title, "Fleet action group")
    assert.equal(noGroup.selectRecords[0].current, "task")
    assert.equal(noGroup.selectRecords[0].values.length, 4)

    const rules = fakeApi({ selects: ["rules", undefined] })
    await chooseFleetCommand(rules.api, undefined, "tui")
    assert.equal(rules.selectRecords[1].title, "Project rules")
    assert.equal(rules.selectRecords[0].current, "rules")

    const maintenance = fakeApi({ selects: ["maintenance", undefined] })
    await chooseFleetCommand(maintenance.api, undefined, "gui")
    assert.equal(maintenance.selectRecords[1].title, "Maintenance")

    const sync = fakeApi({
        selects: ["sync", undefined],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await chooseFleetCommand(sync.api, undefined, "tui")
    assert.equal(sync.selectRecords[1].title, "Board sync")

    const missingTask = fakeApi({ selects: ["task"] })
    await chooseFleetCommand(missingTask.api, undefined, "tui")
    assert.deepEqual(missingTask.alerts, [{ title: "Fleet actions", message: "Select a task first." }])

    const taskAction = fakeApi({ selects: ["task", "dep"], prompts: ["T-0002"] })
    let refreshed = 0
    const current = task()
    await chooseFleetCommand(taskAction.api, current, "tui", () => {
        refreshed++
    })
    assert.equal(taskAction.selectRecords[1].title, "T-0010 · Coverage target")
    assert.equal(refreshed, 1)

    const cancelledAction = fakeApi({ selects: ["task", undefined] })
    await chooseFleetCommand(cancelledAction.api, current, "tui")
    assert.equal(cancelledAction.calls.length, 0)
})

test("runTaskAction forwards prompt and select values for editing commands", async () => {
    const claim = fakeApi({ prompts: [" tui "] })
    await runTaskAction(claim.api, task(), "claim")
    assert.deepEqual(claim.calls, [{ method: "claim", params: { id: "T-0010", owner: "tui" } }])
    assert.deepEqual(claim.toasts, [{ message: "T-0010 claimed", variant: "success" }])

    const attach = fakeApi({ prompts: [" session-1 "] })
    await runTaskAction(attach.api, task(), "attach")
    assert.deepEqual(attach.calls, [{ method: "attach", params: { id: "T-0010", session: "session-1" } }])

    const checkpoint = fakeApi({ prompts: [" note ", " next "] })
    await runTaskAction(checkpoint.api, task(), "checkpoint")
    assert.deepEqual(checkpoint.calls, [{ method: "checkpoint", params: { id: "T-0010", note: "note", next: "next" } }])

    const handoff = fakeApi({ prompts: [" note ", " next "] })
    await runTaskAction(handoff.api, task(), "handoff")
    assert.deepEqual(handoff.calls, [{ method: "handoff", params: { id: "T-0010", note: "note", next: "next" } }])

    const submit = fakeApi({ prompts: [" summary ", " evidence "] })
    await runTaskAction(submit.api, task(), "submit")
    assert.deepEqual(submit.calls, [
        { method: "submit", params: { id: "T-0010", summary: "summary", evidence: "evidence" } },
    ])

    const review = fakeApi({ selects: ["secondary", "BLOCK"], prompts: [" summary ", " file:1 "] })
    await runTaskAction(review.api, task(), "review")
    assert.deepEqual(
        review.selectRecords.map((record) => record.title),
        ["Review role", "Verdict"],
    )
    assert.deepEqual(review.calls, [
        {
            method: "review",
            params: {
                id: "T-0010",
                family: "secondary",
                verdict: "BLOCK",
                summary: "summary",
                findings: "file:1",
            },
        },
    ])
    assert.deepEqual(review.toasts, [{ message: "T-0010 review recorded", variant: "success" }])

    const verify = fakeApi({ selects: ["FAIL"], prompts: [" evidence "] })
    await runTaskAction(verify.api, task(), "verify")
    assert.deepEqual(verify.selectRecords[0].values, ["PASS", "FAIL"])
    assert.deepEqual(verify.calls, [
        { method: "verify", params: { id: "T-0010", status: "FAIL", evidence: "evidence" } },
    ])

    const finish = fakeApi({ confirms: [true], prompts: [" done ", " review gap "] })
    await runTaskAction(finish.api, task(), "finish")
    assert.deepEqual(finish.calls, [
        {
            method: "finish",
            params: { id: "T-0010", summary: "done", degraded_review: "review gap" },
        },
    ])

    const finishWithoutDegraded = fakeApi({ confirms: [true], prompts: [" done ", " "] })
    await runTaskAction(finishWithoutDegraded.api, task(), "finish")
    assert.deepEqual(finishWithoutDegraded.calls, [{ method: "finish", params: { id: "T-0010", summary: "done" } }])
})

test("runTaskAction renders delivery state and records delivery reviews", async () => {
    const delivery = fakeApi({
        call: (method) => (method === "delivery" ? { pull_request_number: 12, checks_state: "green" } : undefined),
    })
    await runTaskAction(delivery.api, task(), "delivery")
    assert.deepEqual(delivery.toasts, [{ message: "Delivery #12 green", variant: "info" }])

    const fresh = fakeApi({ call: (method) => (method === "delivery" ? {} : undefined) })
    await runTaskAction(fresh.api, task(), "delivery")
    assert.deepEqual(fresh.toasts, [{ message: "Delivery  refreshed", variant: "info" }])

    const review = fakeApi({ selects: ["APPROVE_WITH_NOTES"], prompts: [" reviewer ", " summary "] })
    await runTaskAction(review.api, task(), "delivery_review")
    assert.deepEqual(review.selectRecords[0].values, ["APPROVE", "APPROVE_WITH_NOTES", "BLOCK"])
    assert.deepEqual(review.calls, [
        {
            method: "delivery_review",
            params: {
                id: "T-0010",
                verdict: "APPROVE_WITH_NOTES",
                reviewer: "reviewer",
                summary: "summary",
            },
        },
    ])
})

test("runTaskAction confirms destructive commands and then calls the board", async () => {
    const deliver = fakeApi({ confirms: [true] })
    await runTaskAction(deliver.api, task(), "deliver")
    assert.deepEqual(deliver.calls, [{ method: "deliver", params: { id: "T-0010" } }])

    const merge = fakeApi({ confirms: [true] })
    await runTaskAction(merge.api, task(), "merge")
    assert.deepEqual(merge.calls, [{ method: "merge_pr", params: { id: "T-0010" } }])

    const block = fakeApi({ prompts: [" broken "], confirms: [true] })
    await runTaskAction(block.api, task(), "block")
    assert.deepEqual(block.calls, [{ method: "block", params: { id: "T-0010", reason: "broken" } }])
    assert.deepEqual(block.toasts, [{ message: "T-0010 blocked", variant: "warning" }])

    const unblock = fakeApi({ confirms: [true] })
    await runTaskAction(unblock.api, task(), "unblock")
    assert.deepEqual(unblock.calls, [{ method: "unblock", params: { id: "T-0010" } }])

    const cancel = fakeApi({ prompts: [" obsolete "], confirms: [true] })
    await runTaskAction(cancel.api, task(), "cancel")
    assert.deepEqual(cancel.calls, [{ method: "cancel", params: { id: "T-0010", reason: "obsolete" } }])
    assert.deepEqual(cancel.toasts, [{ message: "T-0010 cancelled", variant: "warning" }])

    const retry = fakeApi({ confirms: [true] })
    await runTaskAction(retry.api, task(), "retry")
    assert.deepEqual(retry.calls, [{ method: "retry", params: { id: "T-0010" } }])

    const archive = fakeApi({ prompts: [" archived "], confirms: [true] })
    await runTaskAction(archive.api, task(), "archive")
    assert.deepEqual(archive.calls, [{ method: "archive", params: { id: "T-0010", reason: "archived" } }])

    const restore = fakeApi({ confirms: [true] })
    await runTaskAction(restore.api, task(), "restore")
    assert.deepEqual(restore.calls, [{ method: "restore", params: { id: "T-0010" } }])
})

test("runTaskAction aborts without calls when prompts are missing, empty, or declined", async () => {
    const cases: Array<{
        action: TaskAction
        prompts?: Array<string | undefined>
        selects?: Array<unknown>
        confirms?: Array<boolean | undefined>
    }> = [
        { action: "claim", prompts: [undefined] },
        { action: "attach", prompts: [undefined] },
        { action: "attach", prompts: [""] },
        { action: "checkpoint", prompts: [undefined] },
        { action: "checkpoint", prompts: ["note", undefined] },
        { action: "handoff", prompts: [undefined] },
        { action: "handoff", prompts: ["note", undefined] },
        { action: "handoff", prompts: ["note", ""] },
        { action: "submit", prompts: [undefined] },
        { action: "submit", prompts: ["summary", undefined] },
        { action: "review", selects: [undefined] },
        { action: "review", selects: ["secondary", undefined] },
        { action: "review", selects: ["secondary", "APPROVE"], prompts: [undefined] },
        { action: "review", selects: ["secondary", "APPROVE"], prompts: ["summary", undefined] },
        { action: "verify", selects: [undefined] },
        { action: "verify", selects: ["PASS"], prompts: [undefined] },
        { action: "finish", confirms: [undefined] },
        { action: "finish", confirms: [true], prompts: [undefined] },
        { action: "finish", confirms: [true], prompts: ["summary", undefined] },
        { action: "deliver", confirms: [undefined] },
        { action: "delivery_review", selects: [undefined] },
        { action: "delivery_review", selects: ["APPROVE"], prompts: [undefined] },
        { action: "delivery_review", selects: ["APPROVE"], prompts: [""] },
        { action: "delivery_review", selects: ["APPROVE"], prompts: ["reviewer", undefined] },
        { action: "merge", confirms: [undefined] },
        { action: "block", prompts: [undefined] },
        { action: "block", prompts: [""] },
        { action: "block", prompts: ["reason"], confirms: [undefined] },
        { action: "unblock", confirms: [undefined] },
        { action: "cancel", prompts: [undefined] },
        { action: "cancel", prompts: [""] },
        { action: "cancel", prompts: ["reason"], confirms: [undefined] },
        { action: "retry", confirms: [undefined] },
        { action: "archive", prompts: [undefined] },
        { action: "archive", prompts: [""] },
        { action: "archive", prompts: ["reason"], confirms: [undefined] },
        { action: "restore", confirms: [undefined] },
        { action: "dep", prompts: [undefined] },
        { action: "dep", prompts: [""] },
        { action: "refine", selects: [undefined] },
    ]

    for (const item of cases) {
        const fake = fakeApi({
            prompts: item.prompts,
            selects: item.selects,
            confirms: item.confirms,
        })
        await runTaskAction(fake.api, task(), item.action)
        assert.deepEqual(fake.calls, [], `${item.action} should not call the board`)
        assert.deepEqual(fake.toasts, [], `${item.action} should not toast`)
    }
})

test("runTaskAction renders rules and calls refresh only after a completed action", async () => {
    const withMarkdown = fakeApi({
        call: (method) => (method === "rules" ? { count: 1, rules: [rule], markdown: "# Rules" } : undefined),
    })
    let refreshed = 0
    await runTaskAction(withMarkdown.api, task(), "rules", () => {
        refreshed++
    })
    assert.deepEqual(withMarkdown.calls, [
        {
            method: "rules",
            params: { touches: ["plugin/src/ui-actions.ts"], include_inactive: true },
        },
    ])
    assert.deepEqual(withMarkdown.alerts, [{ title: "Rules for T-0010", message: "# Rules" }])
    assert.equal(refreshed, 1)

    const fallback = fakeApi({
        call: (method) => (method === "rules" ? { count: 3, rules: [], markdown: "" } : undefined),
    })
    await runTaskAction(fallback.api, task(), "rules")
    assert.deepEqual(fallback.alerts, [{ title: "Rules for T-0010", message: "3 rules" }])

    const show = fakeApi()
    await runTaskAction(show.api, task(), "show", () => {
        throw new Error("show must not refresh")
    })
    assert.deepEqual(show.calls, [])
})

// Boundary kind: state-based unit tests for refine. The field list is asserted
// once because the list itself is the behavior; every field and abort path is
// then driven separately through the fake ActionApi.

test("runTaskAction refine offers every editable field and defaults to priority", async () => {
    // Arrange
    const fake = fakeApi({ selects: [undefined] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.selectRecords[0].values, [
        "title",
        "body",
        "acceptance",
        "touches",
        "size",
        "risk",
        "priority",
        "review_count",
        "verify_required",
    ])
    assert.equal(fake.selectRecords[0].current, "priority")
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine updates the size", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["size", "L"] })

    // Act
    await runTaskAction(fake.api, task({ size: "S" }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, size: "L" } }])
    assert.equal(fake.selectRecords[1].current, "S")
})

test("runTaskAction refine aborts when the size selection is dismissed", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["size", undefined] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine updates the risk", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["risk", "risky"] })

    // Act
    await runTaskAction(fake.api, task({ risk: "standard" }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, risk: "risky" } }])
    assert.equal(fake.selectRecords[1].current, "standard")
})

test("runTaskAction refine aborts when the risk selection is dismissed", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["risk", undefined] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine turns verify_required on", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["verify_required"] })

    // Act
    await runTaskAction(fake.api, task({ verify_required: false }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, verify_required: true } }])
})

test("runTaskAction refine turns verify_required off", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["verify_required"] })

    // Act
    await runTaskAction(fake.api, task({ verify_required: true }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, verify_required: false } }])
})

test("runTaskAction refine updates touches from the comma-separated prompt", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["touches"], prompts: [" a, b, "] })

    // Act
    await runTaskAction(fake.api, task({ touches: ["old"] }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, touches: ["a", "b"] } }])
    assert.equal(fake.prompts[0].options?.value, "old")
})

test("runTaskAction refine aborts when the touches prompt is dismissed", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["touches"], prompts: [undefined] })

    // Act
    await runTaskAction(fake.api, task({ touches: [] }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine updates the title", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["title"], prompts: [" New title "] })

    // Act
    await runTaskAction(fake.api, task({ title: "Old title" }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, title: "New title" } }])
    assert.equal(fake.prompts[0].options?.value, "Old title")
})

test("runTaskAction refine aborts when the title prompt is dismissed", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["title"], prompts: [undefined] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine updates the body", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["body"], prompts: [" Body "] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, body: "Body" } }])
    assert.equal(fake.prompts[0].options?.value, "")
})

test("runTaskAction refine updates the priority", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["priority"], prompts: [" 75 "] })

    // Act
    await runTaskAction(fake.api, task({ priority: 60 }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, priority: 75 } }])
    assert.equal(fake.prompts[0].options?.value, "60")
})

test("runTaskAction refine aborts when the priority is not a number", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["priority"], prompts: ["high"] })

    // Act
    await runTaskAction(fake.api, task(), "refine")

    // Assert
    assert.deepEqual(fake.calls, [])
})

test("runTaskAction refine updates the review count", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["review_count"], prompts: ["3"] })

    // Act
    await runTaskAction(fake.api, task({ review_count: 1 }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, review_count: 3 } }])
    assert.equal(fake.prompts[0].options?.value, "1")
})

test("runTaskAction refine updates the acceptance", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["acceptance"], prompts: ["Acceptance text"] })

    // Act
    await runTaskAction(fake.api, task({ acceptance: "Old" }), "refine")

    // Assert
    assert.deepEqual(fake.calls, [
        { method: "refine", params: { id: "T-0010", ready: false, acceptance: "Acceptance text" } },
    ])
})

test("runTaskAction refine renders a boolean field as its editable value", async () => {
    // Arrange
    const fake = fakeApi({ selects: ["custom_flag"], prompts: ["flag"] })
    const booleanTask = { ...task(), custom_flag: true } as BoardTask

    // Act
    await runTaskAction(fake.api, booleanTask, "refine")

    // Assert
    assert.deepEqual(fake.calls, [{ method: "refine", params: { id: "T-0010", ready: false, custom_flag: "flag" } }])
    assert.equal(fake.prompts[0].options?.value, "true")
})

test("runTaskAction adds dependencies and reports errors with and without Error instances", async () => {
    const dep = fakeApi({ prompts: [" T-0002 "] })
    await runTaskAction(dep.api, task(), "dep")
    assert.deepEqual(dep.calls, [{ method: "dep", params: { id: "T-0010", depends_on: ["T-0002"] } }])

    const confirmed = fakeApi({
        confirms: [true],
        call: () => {
            throw new Error("engine down")
        },
    })
    await runTaskAction(confirmed.api, task(), "deliver")
    assert.deepEqual(confirmed.toasts, [{ message: "Deliver PR/MR failed: engine down", variant: "error" }])

    const stringError = fakeApi({
        confirms: [true],
        call: () => {
            throw "offline"
        },
    })
    await runTaskAction(stringError.api, task(), "deliver")
    assert.deepEqual(stringError.toasts, [{ message: "Deliver PR/MR failed: offline", variant: "error" }])
})

test("runTaskAction hides internal failure details", async () => {
    // Arrange
    const fake = fakeApi({
        confirms: [true],
        call: () => {
            throw new Error("session ses_abc123 failed at /Users/dev/project/.fleet/board.sqlite3")
        },
    })

    // Act
    await runTaskAction(fake.api, task(), "deliver")

    // Assert
    assert.deepEqual(fake.toasts, [
        { message: "Deliver PR/MR failed: Check the Fleet log for details.", variant: "error" },
    ])
})

test("rulesMenu lists rules and aborts cleanly when the menu is dismissed", async () => {
    const dismissed = fakeApi({ selects: [undefined] })
    await rulesMenu(dismissed.api)
    assert.deepEqual(dismissed.calls, [])

    const listed = fakeApi({
        selects: ["list"],
        call: (method) => (method === "rules" ? { count: 1, rules: [rule], markdown: "# Project rules" } : undefined),
    })
    await rulesMenu(listed.api)
    assert.deepEqual(listed.calls, [{ method: "rules", params: { include_inactive: true } }])
    assert.deepEqual(listed.alerts, [{ title: "Project rules", message: "# Project rules" }])

    const fallback = fakeApi({
        selects: ["list"],
        call: (method) => (method === "rules" ? { count: 2, rules: [], markdown: "" } : undefined),
    })
    await rulesMenu(fallback.api)
    assert.deepEqual(fallback.alerts, [{ title: "Project rules", message: "2 rules" }])
})

test("rulesMenu adds rules after validating title, text, kind, and severity", async () => {
    const abortCases: Array<{
        prompts?: Array<string | undefined>
        selects?: Array<unknown>
    }> = [
        { prompts: [undefined] },
        { prompts: [""] },
        { prompts: ["Title", undefined] },
        { prompts: ["Title", ""] },
        { prompts: ["Title", "Text"], selects: [undefined] },
        { prompts: ["Title", "Text"], selects: ["requirement", undefined] },
    ]

    for (const item of abortCases) {
        const fake = fakeApi({ prompts: item.prompts, selects: ["add", ...(item.selects ?? [])] })
        await rulesMenu(fake.api)
        assert.deepEqual(fake.calls, [], "add should abort before calling the board")
    }

    let refreshed = 0
    const added = fakeApi({
        selects: ["add", "convention", "should"],
        prompts: [" Title ", " Text "],
    })
    await rulesMenu(added.api, () => {
        refreshed++
    })
    assert.deepEqual(added.calls, [
        {
            method: "rule_add",
            params: { title: "Title", text: "Text", kind: "convention", severity: "should" },
        },
    ])
    assert.deepEqual(added.toasts, [{ message: "Rule added", variant: "success" }])
    assert.equal(refreshed, 1)
    assert.equal(added.selectRecords[1].current, "requirement")
    assert.equal(added.selectRecords[2].current, "must")
})

test("rulesMenu offers canonical rule kinds and records a policy rule through the write port", async () => {
    // Arrange
    const fake = fakeApi({
        selects: ["add", "policy", "must"],
        prompts: ["Policy title", "Policy text"],
    })

    // Act
    await rulesMenu(fake.api)

    // Assert
    assert.deepEqual(fake.selectRecords[0].options, [
        { value: "list", title: "List rules" },
        { value: "add", title: "Add rule" },
        { value: "update", title: "Update rule" },
        { value: "archive", title: "Archive rule" },
        { value: "review", title: "Periodic rules review status / create" },
    ])
    assert.deepEqual(fake.selectRecords[1].options, [
        { value: "requirement", title: "Requirement" },
        { value: "policy", title: "Policy" },
        { value: "convention", title: "Convention" },
        { value: "prevention", title: "Prevention" },
    ])
    assert.equal(
        fake.selectRecords.some((record) => record.options.some((option) => option.value === "forbidden")),
        false,
    )
    assert.deepEqual(fake.calls, [
        {
            method: "rule_add",
            params: { title: "Policy title", text: "Policy text", kind: "policy", severity: "must" },
        },
    ])
    assert.deepEqual(fake.toasts, [{ message: "Rule added", variant: "success" }])
})

test("rulesMenu reviews rule status and skips or creates the review task", async () => {
    const notDue = fakeApi({
        selects: ["review"],
        call: (method) => {
            if (method === "rules") return rulesResponse
            if (method === "rules_review_status") return { due: false }
            return undefined
        },
    })
    await rulesMenu(notDue.api)
    assert.deepEqual(notDue.alerts, [{ title: "Rules review", message: "Not due" }])
    assert.equal(
        notDue.calls.some((call) => call.method === "rules_review"),
        false,
    )

    const declined = fakeApi({
        selects: ["review"],
        confirms: [false],
        call: (method) => {
            if (method === "rules") return rulesResponse
            if (method === "rules_review_status") return { due: true, task_id: "T-0005" }
            return undefined
        },
    })
    await rulesMenu(declined.api)
    assert.match(declined.confirms[0].message, /A rules review is due \(T-0005\)/)
    assert.equal(
        declined.calls.some((call) => call.method === "rules_review"),
        false,
    )

    const created = fakeApi({
        selects: ["review"],
        confirms: [true],
        call: (method) => {
            if (method === "rules") return rulesResponse
            if (method === "rules_review_status") return { due: true }
            if (method === "rules_review") return { task_id: "T-0009", created: true }
            return undefined
        },
    })
    await rulesMenu(created.api)
    assert.match(created.confirms[0].message, /A rules review is due\. Create/)
    assert.deepEqual(created.toasts, [{ message: "Review task T-0009 created", variant: "info" }])

    let reviewedRefresh = 0
    const reused = fakeApi({
        selects: ["review"],
        confirms: [true],
        call: (method) => {
            if (method === "rules") return rulesResponse
            if (method === "rules_review_status") return { due: true, task_id: "T-0009" }
            if (method === "rules_review") return { task_id: "T-0009", created: false }
            return undefined
        },
    })
    await rulesMenu(reused.api, () => {
        reviewedRefresh++
    })
    assert.deepEqual(reused.toasts, [{ message: "Review task T-0009 already open", variant: "info" }])
    assert.equal(reviewedRefresh, 1)
})

test("rulesMenu archives and updates selected rules", async () => {
    const dismissRule = fakeApi({ selects: ["archive", undefined], call: () => rulesResponse })
    await rulesMenu(dismissRule.api)
    assert.equal(
        dismissRule.calls.some((call) => call.method === "rule_archive"),
        false,
    )

    const archiveDeclined = fakeApi({
        selects: ["archive", "R-0001"],
        confirms: [false],
        call: () => rulesResponse,
    })
    await rulesMenu(archiveDeclined.api)
    assert.equal(
        archiveDeclined.calls.some((call) => call.method === "rule_archive"),
        false,
    )

    let archivedRefresh = 0
    const archived = fakeApi({
        selects: ["archive", "R-0001"],
        confirms: [true],
        call: () => rulesResponse,
    })
    await rulesMenu(archived.api, () => {
        archivedRefresh++
    })
    assert.deepEqual(archived.calls, [
        { method: "rules", params: { include_inactive: true } },
        { method: "rule_archive", params: { id: "R-0001" } },
    ])
    assert.deepEqual(archived.toasts, [{ message: "R-0001 archived", variant: "success" }])
    assert.equal(archivedRefresh, 1)

    const updateAbortCases: Array<{
        prompts?: Array<string | undefined>
        selects?: Array<unknown>
    }> = [
        { selects: ["update", undefined] },
        { selects: ["update", "R-0001"], prompts: [undefined] },
        { selects: ["update", "R-0001"], prompts: [""] },
        { selects: ["update", "R-0001"], prompts: ["Title", undefined] },
        { selects: ["update", "R-0001"], prompts: ["Title", ""] },
    ]
    for (const item of updateAbortCases) {
        const fake = fakeApi({ selects: item.selects, prompts: item.prompts, call: () => rulesResponse })
        await rulesMenu(fake.api)
        assert.equal(
            fake.calls.some((call) => call.method === "rule_update"),
            false,
        )
    }

    const updated = fakeApi({
        selects: ["update", "R-0001"],
        prompts: [" New title ", " New text "],
        call: () => rulesResponse,
    })
    await rulesMenu(updated.api)
    assert.deepEqual(updated.calls, [
        { method: "rules", params: { include_inactive: true } },
        { method: "rule_update", params: { id: "R-0001", title: "New title", text: "New text" } },
    ])
    assert.equal(updated.prompts[0].options?.value, "Coverage floor")
    assert.equal(updated.prompts[1].options?.value, "Reach 100%")
    assert.deepEqual(updated.toasts, [{ message: "R-0001 updated", variant: "success" }])

    const missingRule = fakeApi({
        selects: ["update", "R-9999"],
        prompts: ["Title", "Text"],
        call: () => rulesResponse,
    })
    await rulesMenu(missingRule.api)
    assert.equal(missingRule.prompts[0].options?.value, undefined)
    assert.equal(missingRule.prompts[1].options?.value, undefined)
    assert.deepEqual(missingRule.calls.at(-1), {
        method: "rule_update",
        params: { id: "R-9999", title: "Title", text: "Text" },
    })
})

test("rulesMenu reports Error and non-Error failures", async () => {
    const error = fakeApi({
        selects: ["list"],
        call: () => {
            throw new Error("board down")
        },
    })
    await rulesMenu(error.api)
    assert.deepEqual(error.toasts, [{ message: "Rules action failed: board down", variant: "error" }])

    const stringError = fakeApi({
        selects: ["list"],
        call: () => {
            throw "offline"
        },
    })
    await rulesMenu(stringError.api)
    assert.deepEqual(stringError.toasts, [{ message: "Rules action failed: offline", variant: "error" }])
})

test("maintenanceMenu delegates to rules and handles review/complete actions", async () => {
    const dismissed = fakeApi({ selects: [undefined] })
    await maintenanceMenu(dismissed.api)
    assert.equal(dismissed.calls.length, 0)

    const delegated = fakeApi({ selects: ["rules", undefined] })
    await maintenanceMenu(delegated.api)
    assert.equal(delegated.selectRecords[1].title, "Project rules")

    const notDue = fakeApi({
        selects: ["rules_review"],
        call: (method) => (method === "rules_review_status" ? { due: false } : undefined),
    })
    await maintenanceMenu(notDue.api)
    assert.deepEqual(notDue.alerts, [{ title: "Rules review", message: "Not due" }])

    const declined = fakeApi({
        selects: ["rules_review"],
        confirms: [false],
        call: (method) => (method === "rules_review_status" ? { due: true, task_id: "T-0004" } : undefined),
    })
    await maintenanceMenu(declined.api)
    assert.match(declined.confirms[0].message, /\(T-0004\)/)
    assert.equal(
        declined.calls.some((call) => call.method === "rules_review"),
        false,
    )

    const created = fakeApi({
        selects: ["rules_review"],
        confirms: [true],
        call: (method) => {
            if (method === "rules_review_status") return { due: true }
            if (method === "rules_review") return { task_id: "T-0006", created: true }
            return undefined
        },
    })
    await maintenanceMenu(created.api)
    assert.match(created.confirms[0].message, /due\. Create/)
    assert.deepEqual(created.toasts, [{ message: "Review task T-0006 created", variant: "info" }])

    const reused = fakeApi({
        selects: ["rules_review"],
        confirms: [true],
        call: (method) => {
            if (method === "rules_review_status") return { due: true, task_id: "T-0006" }
            if (method === "rules_review") return { task_id: "T-0006", created: false }
            return undefined
        },
    })
    await maintenanceMenu(reused.api)
    assert.deepEqual(reused.toasts, [{ message: "Review task T-0006 already open", variant: "info" }])

    const completeDeclined = fakeApi({ selects: ["rules_complete"], confirms: [undefined] })
    await maintenanceMenu(completeDeclined.api)
    assert.equal(
        completeDeclined.calls.some((call) => call.method === "rules_review_complete"),
        false,
    )

    let refreshed = 0
    const completed = fakeApi({ selects: ["rules_complete"], confirms: [true] })
    await maintenanceMenu(completed.api, () => {
        refreshed++
    })
    assert.deepEqual(completed.calls, [{ method: "rules_review_complete", params: undefined }])
    assert.deepEqual(completed.toasts, [{ message: "Rules review completed", variant: "success" }])
    assert.equal(refreshed, 1)
})

test("maintenanceMenu lists and adds postmortems", async () => {
    const dismissChoice = fakeApi({
        selects: ["postmortems", undefined],
        call: (method) => (method === "postmortems" ? postmortemsResponse : undefined),
    })
    await maintenanceMenu(dismissChoice.api)
    assert.equal(dismissChoice.alerts.length, 0)

    const listed = fakeApi({
        selects: ["postmortems", "list"],
        call: (method) => (method === "postmortems" ? postmortemsResponse : undefined),
    })
    await maintenanceMenu(listed.api)
    assert.deepEqual(listed.alerts, [{ title: "Postmortems", message: "# Postmortems" }])

    const listFallback = fakeApi({
        selects: ["postmortems", "list"],
        call: (method) => (method === "postmortems" ? { count: 4, postmortems: [], markdown: "" } : undefined),
    })
    await maintenanceMenu(listFallback.api)
    assert.deepEqual(listFallback.alerts, [{ title: "Postmortems", message: "4 postmortems" }])

    const addAbortCases: Array<{ prompts: Array<string | undefined> }> = [
        { prompts: [undefined] },
        { prompts: [""] },
        { prompts: ["Title", undefined] },
        { prompts: ["Title", ""] },
        { prompts: ["Title", "Cause", undefined] },
        { prompts: ["Title", "Cause", ""] },
    ]
    for (const item of addAbortCases) {
        const fake = fakeApi({
            selects: ["postmortems", "add"],
            prompts: item.prompts,
            call: (method) => (method === "postmortems" ? postmortemsResponse : undefined),
        })
        await maintenanceMenu(fake.api)
        assert.equal(
            fake.calls.some((call) => call.method === "postmortem_add"),
            false,
        )
    }

    const added = fakeApi({
        selects: ["postmortems", "add"],
        prompts: [" Title ", " Cause ", " Resolution "],
        call: (method) => (method === "postmortems" ? postmortemsResponse : undefined),
    })
    await maintenanceMenu(added.api)
    assert.deepEqual(added.calls, [
        { method: "postmortems", params: { include_closed: true } },
        {
            method: "postmortem_add",
            params: { title: "Title", root_cause: "Cause", resolution: "Resolution" },
        },
    ])
    assert.deepEqual(added.toasts, [{ message: "Postmortem opened", variant: "success" }])
})

test("maintenanceMenu shows postmortems with optional fields and dismisses missing selections", async () => {
    const dismissItem = fakeApi({
        selects: ["postmortems", "show", undefined],
        call: (method) => (method === "postmortems" ? postmortemsResponse : undefined),
    })
    await maintenanceMenu(dismissItem.api)
    assert.equal(dismissItem.alerts.length, 0)

    const shown = fakeApi({
        selects: ["postmortems", "show", "PM-0001"],
        call: (method) => {
            if (method === "postmortems") return postmortemsResponse
            if (method === "postmortem_show") return postmortem
            return undefined
        },
    })
    await maintenanceMenu(shown.api)
    assert.deepEqual(shown.alerts, [
        {
            title: "PM-0001 · Outage",
            message: [
                "status open · severity major",
                "impact: Impact",
                "root cause: Cause",
                "detection: Detection",
                "resolution: Resolution",
                "prevention: Prevention",
                "rules: R-0001",
                "gates: T-0001",
            ].join("\n"),
        },
    ])

    const sparse = { ...postmortem, impact: "", detection: "", prevention: "", rule_ids: [], gate_task_ids: [] }
    const sparseShow = fakeApi({
        selects: ["postmortems", "show", "PM-0001"],
        call: (method) => {
            if (method === "postmortems") return { count: 1, postmortems: [sparse], markdown: "" }
            if (method === "postmortem_show") return sparse
            return undefined
        },
    })
    await maintenanceMenu(sparseShow.api)
    const message = sparseShow.alerts[0].message
    assert.match(message, /impact: —/)
    assert.match(message, /detection: —/)
    assert.match(message, /prevention: —/)
    assert.match(message, /rules: —/)
    assert.match(message, /gates: —/)
})

test("maintenanceMenu closes postmortems after filtering and confirming", async () => {
    const closed = { ...postmortem, id: "PM-0002", status: "closed", title: "Closed" }
    const data = { count: 2, postmortems: [postmortem, closed], markdown: "" }

    const declined = fakeApi({
        selects: ["postmortems", "close", "PM-0001"],
        confirms: [false],
        call: (method) => (method === "postmortems" ? data : undefined),
    })
    await maintenanceMenu(declined.api)
    assert.equal(
        declined.calls.some((call) => call.method === "postmortem_close"),
        false,
    )
    assert.deepEqual(declined.selectRecords[2].values, ["PM-0001"])

    const dismissed = fakeApi({
        selects: ["postmortems", "close", undefined],
        call: (method) => (method === "postmortems" ? data : undefined),
    })
    await maintenanceMenu(dismissed.api)
    assert.equal(
        dismissed.calls.some((call) => call.method === "postmortem_close"),
        false,
    )

    const closedAction = fakeApi({
        selects: ["postmortems", "close", "PM-0001"],
        confirms: [true],
        call: (method) => (method === "postmortems" ? data : undefined),
    })
    await maintenanceMenu(closedAction.api)
    assert.deepEqual(closedAction.calls, [
        { method: "postmortems", params: { include_closed: true } },
        { method: "postmortem_close", params: { id: "PM-0001" } },
    ])
    assert.deepEqual(closedAction.toasts, [{ message: "PM-0001 closed", variant: "success" }])
})

test("maintenanceMenu updates postmortems across every status default", async () => {
    const abortCases: Array<{
        prompts?: Array<string | undefined>
        selects?: Array<unknown>
    }> = [
        { selects: [undefined] },
        { prompts: [undefined] },
        { prompts: [""] },
        { prompts: ["Title", undefined] },
        { prompts: ["Title", "Summary"], selects: [undefined] },
        { prompts: ["Title", "Summary"], selects: ["open", undefined] },
        { prompts: ["Title", "Summary"], selects: ["open", ""] },
        { prompts: ["Title", "Summary", "Cause"], selects: ["open", "Cause", undefined] },
        { prompts: ["Title", "Summary", "Cause"], selects: ["open", "Cause", ""] },
        {
            prompts: ["Title", "Summary", "Cause", "Resolution"],
            selects: ["open", "Cause", "Resolution", undefined],
        },
    ]
    for (const item of abortCases) {
        const data = {
            count: 1,
            postmortems: [{ ...postmortem, status: "open" }],
            markdown: "",
        }
        const fake = fakeApi({
            selects: ["postmortems", "update", "PM-0001", ...(item.selects ?? [])],
            prompts: item.prompts,
            call: (method) => (method === "postmortems" ? data : undefined),
        })
        await maintenanceMenu(fake.api)
        assert.equal(
            fake.calls.some((call) => call.method === "postmortem_update"),
            false,
        )
    }

    const statuses: Array<{ existing: string; expected: string }> = [
        { existing: "open", expected: "open" },
        { existing: "monitoring", expected: "monitoring" },
        { existing: "closed", expected: "closed" },
    ]
    for (const item of statuses) {
        const data = {
            count: 1,
            postmortems: [{ ...postmortem, status: item.existing }],
            markdown: "",
        }
        const updated = fakeApi({
            selects: ["postmortems", "update", "PM-0001", item.expected],
            prompts: [" New title ", " New summary ", " New cause ", " New resolution ", " New prevention "],
            call: (method) => (method === "postmortems" ? data : undefined),
        })
        await maintenanceMenu(updated.api)
        assert.equal(updated.selectRecords[3].current, item.expected)
        assert.deepEqual(updated.calls.at(-1), {
            method: "postmortem_update",
            params: {
                id: "PM-0001",
                title: "New title",
                summary: "New summary",
                status: item.expected,
                root_cause: "New cause",
                resolution: "New resolution",
                prevention: "New prevention",
            },
        })
        assert.deepEqual(updated.toasts, [{ message: "PM-0001 updated", variant: "success" }])
    }

    const missing = fakeApi({
        selects: ["postmortems", "update", "PM-9999", "open"],
        prompts: [" Title ", " Summary ", " Cause ", " Resolution ", " Prevention "],
        call: (method) => (method === "postmortems" ? { count: 0, postmortems: [], markdown: "" } : undefined),
    })
    await maintenanceMenu(missing.api)
    assert.equal(missing.selectRecords[3].current, "open")
    assert.deepEqual(missing.calls.at(-1), {
        method: "postmortem_update",
        params: {
            id: "PM-9999",
            title: "Title",
            summary: "Summary",
            status: "open",
            root_cause: "Cause",
            resolution: "Resolution",
            prevention: "Prevention",
        },
    })
})

test("maintenanceMenu handles board review lifecycle and errors", async () => {
    const notDue = fakeApi({
        selects: ["board_review"],
        call: (method) => (method === "board_review_status" ? { due: false } : undefined),
    })
    await maintenanceMenu(notDue.api)
    assert.deepEqual(notDue.alerts, [{ title: "Board review", message: "Not due" }])

    const declined = fakeApi({
        selects: ["board_review"],
        confirms: [false],
        call: (method) => (method === "board_review_status" ? { due: true, task_id: "T-0003" } : undefined),
    })
    await maintenanceMenu(declined.api)
    assert.match(declined.confirms[0].message, /\(T-0003\)/)
    assert.equal(
        declined.calls.some((call) => call.method === "board_review"),
        false,
    )

    const created = fakeApi({
        selects: ["board_review"],
        confirms: [true],
        call: (method) => {
            if (method === "board_review_status") return { due: true }
            if (method === "board_review") return { task_id: "T-0007", created: true }
            return undefined
        },
    })
    await maintenanceMenu(created.api)
    assert.deepEqual(created.toasts, [{ message: "Review task T-0007 created", variant: "info" }])

    const reused = fakeApi({
        selects: ["board_review"],
        confirms: [true],
        call: (method) => {
            if (method === "board_review_status") return { due: true, task_id: "T-0007" }
            if (method === "board_review") return { task_id: "T-0007", created: false }
            return undefined
        },
    })
    await maintenanceMenu(reused.api)
    assert.deepEqual(reused.toasts, [{ message: "Review task T-0007 already open", variant: "info" }])

    const completeDeclined = fakeApi({ selects: ["board_complete"], confirms: [undefined] })
    await maintenanceMenu(completeDeclined.api)
    assert.equal(
        completeDeclined.calls.some((call) => call.method === "board_review_complete"),
        false,
    )

    const completed = fakeApi({ selects: ["board_complete"], confirms: [true] })
    await maintenanceMenu(completed.api)
    assert.deepEqual(completed.calls, [{ method: "board_review_complete", params: undefined }])
    assert.deepEqual(completed.toasts, [{ message: "Board review completed", variant: "success" }])

    const error = fakeApi({
        selects: ["rules_complete"],
        confirms: [true],
        call: () => {
            throw new Error("board down")
        },
    })
    await maintenanceMenu(error.api)
    assert.deepEqual(error.toasts, [{ message: "Maintenance action failed: board down", variant: "error" }])

    const stringError = fakeApi({
        selects: ["board_complete"],
        confirms: [true],
        call: () => {
            throw "offline"
        },
    })
    await maintenanceMenu(stringError.api)
    assert.deepEqual(stringError.toasts, [{ message: "Maintenance action failed: offline", variant: "error" }])
})

const SYNC_SELECTS: unknown[] = ["github", "bidirectional", true, false, false, "skip"]
const SYNC_PROMPTS = ["acme", "widgets", "4", "Delivery", "Todo", "Ready", "In Progress", "Review", "Blocked", "Done"]

test("syncMenu renders status for configured and empty boards", async () => {
    const configured = fakeApi({
        root: "/sync/status/configured",
        selects: ["status"],
        call: (method) =>
            method === "sync_status"
                ? syncStatus({}, { last_run_at: "2026-01-03T00:00:00Z", last_result: "success" })
                : undefined,
    })
    await syncMenu(configured.api)
    const configuredMessage = configured.alerts[0].message
    assert.match(configuredMessage, /config: github\/bidirectional enabled=false/)
    assert.match(configuredMessage, /board: acme\/widgets#4/)
    assert.match(configuredMessage, /import_new=true/)
    assert.match(configuredMessage, /mapping: backlog=Todo/)
    assert.match(configuredMessage, /last: 2026-01-03T00:00:00Z · success/)

    const empty = fakeApi({
        root: "/sync/status/empty",
        selects: ["status"],
        call: (method) =>
            method === "sync_status"
                ? syncStatus(
                      {
                          enabled: true,
                          provider: "github",
                          mode: "bidirectional",
                          board: {},
                          mapping: {},
                      },
                      {},
                  )
                : undefined,
    })
    await syncMenu(empty.api)
    const emptyMessage = empty.alerts[0].message
    assert.match(emptyMessage, /config: github\/bidirectional enabled=true/)
    assert.match(emptyMessage, /board: —/)
    assert.match(emptyMessage, /mapping: —/)
    assert.match(emptyMessage, /last: never · —/)

    const missingConfig = syncStatus({}, {})
    missingConfig.config_exists = false
    missingConfig.config.mapping = undefined as unknown as Record<string, string>
    const missing = fakeApi({
        root: "/sync/status/missing",
        selects: ["status"],
        call: (method) => (method === "sync_status" ? missingConfig : undefined),
    })
    await syncMenu(missing.api)
    assert.match(missing.alerts[0].message, /config: missing/)
    assert.match(missing.alerts[0].message, /mapping: —/)
})

test("syncMenu dismisses and disables sync", async () => {
    const dismissed = fakeApi({
        root: "/sync/dismissed",
        selects: [undefined],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(dismissed.api)
    assert.equal(dismissed.alerts.length, 0)

    const declined = fakeApi({
        root: "/sync/disable/declined",
        selects: ["disable"],
        confirms: [undefined],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(declined.api)
    assert.equal(
        declined.calls.some((call) => call.method === "sync_disable"),
        false,
    )

    let refreshed = 0
    const disabled = fakeApi({
        root: "/sync/disable/done",
        selects: ["disable"],
        confirms: [true],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(disabled.api, () => {
        refreshed++
    })
    assert.deepEqual(disabled.calls, [
        { method: "sync_status", params: undefined },
        { method: "sync_disable", params: undefined },
    ])
    assert.deepEqual(disabled.toasts, [{ message: "Board sync disabled", variant: "success" }])
    assert.equal(refreshed, 1)
})

test("syncMenu runs sync now for dry-run, decline, conflicts, and clean results", async () => {
    const dismissed = fakeApi({
        root: "/sync/now/dismissed",
        selects: ["now", undefined],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(dismissed.api)
    assert.equal(
        dismissed.calls.some((call) => call.method === "sync_now"),
        false,
    )

    const declined = fakeApi({
        root: "/sync/now/declined",
        selects: ["now", false],
        confirms: [undefined],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(declined.api)
    assert.equal(
        declined.calls.some((call) => call.method === "sync_now"),
        false,
    )

    let refreshed = 0
    const conflicts = fakeApi({
        root: "/sync/now/conflicts",
        selects: ["now", false],
        confirms: [true],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_now") return { imported: 1, pulled: 2, pushed: 3, conflicts: 4 }
            return undefined
        },
    })
    await syncMenu(conflicts.api, () => {
        refreshed++
    })
    assert.deepEqual(conflicts.calls.at(-1), {
        method: "sync_now",
        params: { dry_run: false },
    })
    assert.deepEqual(conflicts.toasts, [{ message: "sync: +1 pull 2 push 3 conflicts 4", variant: "warning" }])
    assert.equal(refreshed, 1)

    const dryRun = fakeApi({
        root: "/sync/now/dry",
        selects: ["now", true],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_now") return { imported: 0, pulled: 0, pushed: 0, conflicts: 0 }
            return undefined
        },
    })
    await syncMenu(dryRun.api)
    assert.equal(dryRun.confirms.length, 0)
    assert.deepEqual(dryRun.calls.at(-1), {
        method: "sync_now",
        params: { dry_run: true },
    })
    assert.deepEqual(dryRun.toasts, [{ message: "sync: +0 pull 0 push 0 conflicts 0", variant: "success" }])
})

test("syncMenu plans a full configuration and reports actions, warnings, and board errors", async () => {
    const plan = syncPlan({
        board: {
            provider: "github",
            exists: true,
            name: "Delivery",
            error: "rate limited",
            used_issues_fallback: false,
        },
        actions: [
            { action: "create", task_id: "T-0001", remote_id: "#24", reason: "" },
            { action: "push", reason: "" },
        ],
        warnings: ["first warning"],
        remote_count: 3,
        linked_count: 1,
    })
    const fake = fakeApi({
        root: "/sync/plan/full",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan") return plan
            return undefined
        },
    })
    await syncMenu(fake.api, undefined, "plan")
    assert.deepEqual(fake.calls.at(-1), {
        method: "sync_plan",
        params: {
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
    })
    const message = fake.alerts[0].message
    assert.match(message, /board: Delivery \(rate limited\)/)
    assert.match(message, /remote: 3 · linked: 1/)
    assert.match(message, /actions: create T-0001 #24, push/)
    assert.match(message, /warnings:\n- first warning/)
})

test("syncMenu hides raw board errors and warnings from the plan dialog", async () => {
    // Arrange
    const rawError = "session ses_abc123 at /Users/dev/project/.fleet/board.sqlite3"
    const plan = syncPlan({
        board: {
            provider: "github",
            exists: true,
            name: "Delivery",
            error: rawError,
            used_issues_fallback: false,
        },
        warnings: [rawError, "safe warning"],
    })
    const fake = fakeApi({
        root: "/sync/plan/redacted",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => (method === "sync_plan" ? plan : syncStatus()),
    })

    // Act
    await syncMenu(fake.api, undefined, "plan")

    // Assert
    const message = fake.alerts[0].message
    assert.match(message, /board: Delivery\n/)
    assert.match(message, /warnings:\n- safe warning\n?$/)
    assert.equal(message.includes("ses_abc123"), false)
    assert.equal(message.includes("/Users/dev"), false)
    assert.equal(message.includes(".fleet"), false)
    assert.equal(message.includes("sqlite"), false)
    assert.equal(message.includes("- session"), false)
})

test("syncMenu hides status-code diagnostics from board errors and plan warnings while preserving safe warnings", async () => {
    // Arrange
    const rawError = "sync failed: 401 Unauthorized"
    const plan = syncPlan({
        board: {
            provider: "gitlab",
            exists: true,
            name: "Delivery",
            error: rawError,
            used_issues_fallback: false,
        },
        warnings: [rawError, "503 Service Unavailable", "safe warning"],
    })
    const fake = fakeApi({
        root: "/sync/plan/redacted",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => (method === "sync_plan" ? plan : syncStatus()),
    })

    // Act
    await syncMenu(fake.api, undefined, "plan")

    // Assert
    const message = fake.alerts[0].message
    assert.match(message, /warnings:\n- safe warning\n?$/)
    assert.equal(message.includes("401"), false)
    assert.equal(message.includes("503"), false)
    assert.equal(message.includes("Unauthorized"), false)
    assert.equal(message.includes("Service Unavailable"), false)
})

test("syncMenu plans sparse configurations with fallbacks and missing boards", async () => {
    const sparse = fakeApi({
        root: "/sync/plan/sparse",
        selects: ["gitlab", "import", false, true, true, "block"],
        prompts: ["", "", "", "", "", "", "", "", "", ""],
        call: (method) => {
            if (method === "sync_status")
                return syncStatus({
                    provider: "gitlab",
                    mode: "import",
                    board: {},
                    mapping: {},
                    import_new: false,
                    export_new: true,
                    close_remote_on_done: true,
                    conflict_policy: "block",
                })
            if (method === "sync_plan")
                return syncPlan({
                    provider: "gitlab",
                    board: {
                        provider: "gitlab",
                        exists: true,
                        url: "https://example.test/board",
                        used_issues_fallback: false,
                    },
                    actions: [],
                })
            return undefined
        },
    })
    await syncMenu(sparse.api, undefined, "plan")
    assert.deepEqual(sparse.calls.at(-1), {
        method: "sync_plan",
        params: {
            provider: "gitlab",
            mode: "import",
            board: { owner: "" },
            mapping: { backlog: "", ready: "", doing: "", review: "", blocked: "", done: "" },
            import_new: false,
            export_new: true,
            close_remote_on_done: true,
            conflict_policy: "block",
        },
    })
    assert.match(sparse.alerts[0].message, /board: https:\/\/example.test\/board/)
    assert.match(sparse.alerts[0].message, /actions: none/)
    assert.match(sparse.alerts[0].message, /warnings: none/)

    const found = fakeApi({
        root: "/sync/plan/found",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan")
                return syncPlan({
                    board: {
                        provider: "github",
                        exists: true,
                        used_issues_fallback: false,
                    },
                })
            return undefined
        },
    })
    await syncMenu(found.api, undefined, "plan")
    assert.match(found.alerts[0].message, /board: found/)

    const missing = fakeApi({
        root: "/sync/plan/missing",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan")
                return syncPlan({
                    board: {
                        provider: "github",
                        exists: false,
                        used_issues_fallback: false,
                    },
                })
            return undefined
        },
    })
    await syncMenu(missing.api, undefined, "plan")
    assert.match(missing.alerts[0].message, /board: missing/)
})

test("syncMenu normalizes malformed stored sync config to safe defaults", async () => {
    const fake = fakeApi({
        root: "/sync/plan/malformed",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status")
                return syncStatus({
                    provider: "bitbucket",
                    mode: "mirror",
                    conflict_policy: "whatever",
                    mapping: undefined as unknown as Record<string, string>,
                    import_new: undefined as unknown as boolean,
                    export_new: undefined as unknown as boolean,
                    close_remote_on_done: undefined as unknown as boolean,
                })
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(fake.api, undefined, "plan")
    assert.equal(fake.selectRecords[0].current, "github")
    assert.equal(fake.selectRecords[1].current, "bidirectional")
    assert.equal(fake.prompts[4].options?.value, "Todo")
    assert.equal(fake.prompts[5].options?.value, "Todo")
    assert.equal(fake.prompts[6].options?.value, "In Progress")
    assert.equal(fake.prompts[7].options?.value, "In Review")
    assert.deepEqual(fake.calls.at(-1), {
        method: "sync_plan",
        params: {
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
    })
})

test("syncMenu falls back to defaults for malformed mapping values", async () => {
    const fake = fakeApi({
        root: "/sync/plan/malformed/mapping",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status")
                return syncStatus({
                    mapping: {
                        backlog: null,
                        ready: undefined,
                        doing: "Backlog",
                        review: "",
                    } as unknown as Record<string, string>,
                })
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(fake.api, undefined, "plan")
    assert.equal(fake.prompts[4].options?.value, "Todo")
    assert.equal(fake.prompts[5].options?.value, "Todo")
    assert.equal(fake.prompts[6].options?.value, "Backlog")
    assert.equal(fake.prompts[7].options?.value, "")
    assert.equal(fake.prompts[8].options?.value, "Blocked")
    assert.equal(fake.prompts[9].options?.value, "Done")
})

test("syncMenu starts a fresh export-mode draft from stored config", async () => {
    const fake = fakeApi({
        root: "/sync/plan/export/fresh",
        selects: ["github", "export", true, false, false, "skip"],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus({ mode: "export" })
            if (method === "sync_plan") return syncPlan({ mode: "export" })
            return undefined
        },
    })
    await syncMenu(fake.api, undefined, "plan")
    assert.equal(fake.selectRecords[1].title, "Sync mode")
    assert.equal(fake.selectRecords[1].current, "export")
    assert.deepEqual(fake.calls.at(-1), {
        method: "sync_plan",
        params: {
            provider: "github",
            mode: "export",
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
    })
    assert.match(fake.alerts[0].message, /^github\/export/)
})

test("syncMenu enables the planned configuration only after confirmation", async () => {
    let refreshed = 0
    const enabled = fakeApi({
        root: "/sync/enable/done",
        selects: ["enable", ...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        confirms: [true],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(enabled.api, () => {
        refreshed++
    })
    assert.deepEqual(enabled.calls.at(-1), {
        method: "sync_enable",
        params: {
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
            confirmed: true,
        },
    })
    assert.deepEqual(enabled.toasts, [{ message: "Board sync enabled", variant: "success" }])
    assert.equal(refreshed, 1)

    const declined = fakeApi({
        root: "/sync/enable/declined",
        selects: ["enable", ...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        confirms: [undefined],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(declined.api)
    assert.equal(
        declined.calls.some((call) => call.method === "sync_enable"),
        false,
    )

    const missingBoard = fakeApi({
        root: "/sync/enable/missing",
        selects: ["enable", ...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan")
                return syncPlan({
                    board: {
                        provider: "github",
                        exists: false,
                        used_issues_fallback: false,
                    },
                })
            return undefined
        },
    })
    await syncMenu(missingBoard.api)
    assert.match(missingBoard.alerts[0].message, /The board is missing; sync was not enabled/)
    assert.equal(
        missingBoard.calls.some((call) => call.method === "sync_enable"),
        false,
    )
})

test("syncMenu aborts configuration collection at every prompt and select", async () => {
    const cases: Array<{ selects: unknown[]; prompts: Array<string | undefined> }> = [
        { selects: [undefined], prompts: [...SYNC_PROMPTS] },
        { selects: ["github", undefined], prompts: [...SYNC_PROMPTS] },
        { selects: [...SYNC_SELECTS], prompts: [undefined] },
        { selects: [...SYNC_SELECTS], prompts: ["acme", undefined] },
        { selects: [...SYNC_SELECTS], prompts: ["acme", "widgets", undefined] },
        { selects: [...SYNC_SELECTS], prompts: ["acme", "widgets", "4", undefined] },
        { selects: ["github", "bidirectional", undefined], prompts: [...SYNC_PROMPTS] },
        { selects: ["github", "bidirectional", true, undefined], prompts: [...SYNC_PROMPTS] },
        { selects: ["github", "bidirectional", true, false, undefined], prompts: [...SYNC_PROMPTS] },
        {
            selects: ["github", "bidirectional", true, false, false, undefined],
            prompts: [...SYNC_PROMPTS],
        },
        { selects: [...SYNC_SELECTS], prompts: ["acme", "widgets", "4", "Delivery", undefined] },
    ]

    for (const [index, item] of cases.entries()) {
        const fake = fakeApi({
            root: `/sync/abort/${index}`,
            selects: [...item.selects],
            prompts: [...item.prompts],
            call: (method) => (method === "sync_status" ? syncStatus() : undefined),
        })
        await syncMenu(fake.api, undefined, "plan")
        assert.equal(
            fake.calls.some((call) => call.method === "sync_plan"),
            false,
        )
    }
})

test("syncMenu rejects a non-numeric board number before planning", async () => {
    const fake = fakeApi({
        root: "/sync/number/invalid",
        selects: [...SYNC_SELECTS],
        prompts: ["acme", "widgets", "many", "Delivery", "Todo", "Ready", "In Progress", "Review", "Blocked", "Done"],
        call: (method) => (method === "sync_status" ? syncStatus() : undefined),
    })
    await syncMenu(fake.api, undefined, "plan")
    assert.deepEqual(fake.toasts, [{ message: "Board number must be numeric", variant: "error" }])
    assert.equal(
        fake.calls.some((call) => call.method === "sync_plan"),
        false,
    )
})

test("syncMenu reuses the in-memory draft for the same repository root", async () => {
    const root = "/sync/draft/reuse"
    const first = fakeApi({
        root,
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(first.api, undefined, "plan")
    assert.equal(first.selectRecords[0].current, "github")

    const second = fakeApi({
        root,
        selects: ["gitlab", "export", false, true, true, "block"],
        prompts: ["other", "repo", "9", "Other", "A", "B", "C", "D", "E", "F"],
        call: (method) => {
            if (method === "sync_status")
                return syncStatus({
                    provider: "gitlab",
                    mode: "export",
                    board: { owner: "other" },
                })
            if (method === "sync_plan") return syncPlan()
            return undefined
        },
    })
    await syncMenu(second.api, undefined, "plan")
    assert.equal(second.selectRecords[0].current, "github")
    assert.equal(second.selectRecords[1].current, "bidirectional")
    assert.equal(second.prompts[0].options?.value, "acme")
})

test("syncMenu reports Error and non-Error failures", async () => {
    const error = fakeApi({
        root: "/sync/error/error",
        selects: ["status"],
        call: () => {
            throw new Error("remote down")
        },
    })
    await syncMenu(error.api)
    assert.deepEqual(error.toasts, [{ message: "Sync action failed: remote down", variant: "error" }])

    const stringError = fakeApi({
        root: "/sync/error/string",
        selects: ["status"],
        call: () => {
            throw "offline"
        },
    })
    await syncMenu(stringError.api)
    assert.deepEqual(stringError.toasts, [{ message: "Sync action failed: offline", variant: "error" }])
})

test("quotaLine hides raw quota reasons that expose internals", () => {
    // Arrange
    const quota = { degraded: true, selected: [], reason: "session ses_abc123 failed" }

    // Act
    const actual = quotaLine(quota)

    // Assert
    assert.equal(actual, "quota degraded")
})

test("quotaLine keeps a safe quota reason", () => {
    // Arrange
    const quota = { degraded: false, selected: [], reason: "peak window" }

    // Act
    const actual = quotaLine(quota)

    // Assert
    assert.equal(actual, "quota healthy · peak window")
})

test("syncStatusLine, quotaLine, and reviewRateLine render every state", () => {
    assert.equal(syncStatusLine(), "sync —")
    assert.equal(syncStatusLine({ ...syncStatus(), config_exists: false }), "sync not configured")
    assert.equal(syncStatusLine(syncStatus({ enabled: true })), "sync github/bidirectional on · 0 links · 0 conflicts")
    assert.equal(
        syncStatusLine(syncStatus({ enabled: false })),
        "sync github/bidirectional off · 0 links · 0 conflicts",
    )

    assert.equal(quotaLine(), "quota —")
    assert.equal(
        quotaLine({ degraded: true, selected: [{ family: "secondary", model: "m" }] }),
        "quota secondary degraded",
    )
    assert.equal(quotaLine({ degraded: false, selected: [{ family: "primary", model: "m" }] }), "quota primary")
    assert.equal(quotaLine({ degraded: true, selected: [] }), "quota degraded")
    assert.equal(quotaLine({ degraded: false, selected: [] }), "quota healthy")
    assert.equal(quotaLine({ degraded: false, reason: "none left" }), "quota healthy · none left")
    assert.equal(quotaLine({ degraded: true, reason: "fallback" }), "quota degraded · fallback")

    assert.equal(reviewRateLine(0), "review blocks 0%")
    assert.equal(reviewRateLine(0.336), "review blocks 34%")
})

const actionFailureCases: ReadonlyArray<readonly [string, string, unknown, string]> = [
    [
        "an engine timeout",
        "Sync",
        new Error(
            "oc-fleet engine timed out on status after 10s; engine busy with deliver (42s), retry when it finishes",
        ),
        "Sync action failed: Check the Fleet log for details. (see plugin.engine.rpc_failed)",
    ],
    [
        "a host HTTP failure",
        "Maintenance",
        new Error("fleet call status failed (HTTP 500, host gave no reason); see plugin.engine.rpc_failed in the log"),
        "Maintenance action failed: Check the Fleet log for details. (see plugin.engine.rpc_failed)",
    ],
    ["a safe Error message", "Rules", new Error("offline"), "Rules action failed: offline"],
    ["a safe string failure", "Rules", "plain", "Rules action failed: plain"],
]

for (const [name, label, error, expected] of actionFailureCases) {
    test(`actionFailure hides engine internals for ${name}`, () => {
        // Arrange
        const failure = error

        // Act
        const text = actionFailure(label, failure)

        // Assert
        assert.equal(text, expected)
    })
}

test("attachmentFailure hides internal attachment error details", () => {
    // Arrange
    const error = new Error("session ses_abc123 failed at /Users/dev/project/.fleet/board.sqlite3")

    // Act
    const text = attachmentFailure("open", error)

    // Assert
    assert.equal(text, "Attachment open failed: Check the Fleet log for details.")
})

test("syncMenu hides internal board errors in the sync plan summary", async () => {
    // Arrange
    const plan = syncPlan({
        board: {
            provider: "github",
            exists: true,
            name: "Delivery",
            error: "SQLite locked at /Users/dev/project/.fleet/board.sqlite3",
            used_issues_fallback: false,
        },
    })
    const fake = fakeApi({
        root: "/sync/plan/internal",
        selects: [...SYNC_SELECTS],
        prompts: [...SYNC_PROMPTS],
        call: (method) => {
            if (method === "sync_status") return syncStatus()
            if (method === "sync_plan") return plan
            return undefined
        },
    })

    // Act
    await syncMenu(fake.api, undefined, "plan")

    // Assert
    const message = fake.alerts[0].message
    assert.match(message, /board: Delivery/)
    assert.equal(message.includes("ses_"), false)
    assert.equal(message.includes(".fleet"), false)
})
