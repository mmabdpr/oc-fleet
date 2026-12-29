import assert from "node:assert/strict"
import test from "node:test"
import { defineContractSuite, type ContractCase, type ContractImplementation } from "./contract-suite.ts"
import {
    BoardUiHandlerFailureError,
    createFakeTask,
    createFakeUi,
    createFakeView,
    createPsychoscriptHostFixture,
    findUiNode,
    loadPsychoscript,
    psychoscriptPath,
    type BoardModel,
    type BoardModelModule,
    type BoardState,
    type BoardTask,
    type BoardViewHandlers,
    type BoardViewModule,
    type FakeUiNode,
    type HostModule,
} from "../support/psychoscript.ts"

// Boundary kind (R-0003): contract tests for the Psychoscript @opencode/ui
// board view adapter. The same semantic cases run against the pure view module
// rendered with the owned UI double and against the real host adapter wired
// through the documented Psychoscript window context. Cases assert node
// semantics, memo versioning, conditional rendering, and event dispatch to the
// owned controller handlers without touching host storage or engine state.

type RenderedBoard = {
    node: FakeUiNode
    memos: Array<{ key: string; version: string | number }>
}

type BoardUiSubject = {
    render(model: BoardModel, handlers: BoardViewHandlers): RenderedBoard
    renderDetail(model: BoardModel, handlers: BoardViewHandlers): RenderedBoard
    rpcCalls?: () => number
}

const modelModule = loadPsychoscript<BoardModelModule>(psychoscriptPath("board-model.js"))
const viewModule = loadPsychoscript<BoardViewModule>(psychoscriptPath("view.js"))
const hostModule = loadPsychoscript<HostModule>(psychoscriptPath("host.js"))

function assertRendered(node: FakeUiNode | null | undefined): FakeUiNode {
    if (!node) throw new Error("board render returned no node")
    return node
}

const implementations: readonly ContractImplementation<BoardUiSubject>[] = [
    {
        name: "owned view module with UI contract double",
        create() {
            const ui = createFakeUi()
            return {
                render(model, handlers) {
                    const fixture = createFakeView()
                    const node = assertRendered(
                        viewModule
                            .createView(modelModule.PANEL_DESIGN_TOKENS)
                            .renderBoard(ui, fixture.view, model, handlers),
                    )
                    return { node, memos: fixture.memos }
                },
                renderDetail(model, handlers) {
                    const fixture = createFakeView()
                    const node = assertRendered(
                        viewModule
                            .createView(modelModule.PANEL_DESIGN_TOKENS)
                            .renderTaskDetail(ui, fixture.view, model, handlers),
                    )
                    return { node, memos: fixture.memos }
                },
            }
        },
    },
    {
        name: "host adapter @opencode/ui boundary",
        create() {
            const fixture = createPsychoscriptHostFixture()
            const host = hostModule.createPsychoscriptHost(
                fixture.ctx,
                createFakeUi(),
                createFakeTask().task,
                modelModule.PANEL_DESIGN_TOKENS,
            )
            return {
                render(model, handlers) {
                    const viewFixture = createFakeView()
                    const node = assertRendered(host.renderBoard(viewFixture.view, model, handlers))
                    return { node, memos: viewFixture.memos }
                },
                renderDetail(model, handlers) {
                    const viewFixture = createFakeView()
                    const node = assertRendered(host.renderTaskDetail(viewFixture.view, model, handlers))
                    return { node, memos: viewFixture.memos }
                },
                rpcCalls: () => fixture.rpcCalls.length,
            }
        },
    },
]

const HANDLER_NAMES: ReadonlyArray<keyof BoardViewHandlers> = [
    "refresh",
    "tick",
    "pause",
    "resume",
    "restartLoop",
    "add",
    "search",
    "clearFilter",
    "chooseBoardTags",
    "chooseColumnTags",
    "toggleSync",
    "chooseSort",
    "flipSort",
    "switchView",
    "openTask",
    "openLinkedTask",
    "taskActions",
    "fleetActions",
    "openRules",
    "closeRules",
    "refreshRules",
    "closeGlossary",
    "refreshGlossary",
    "addRule",
    "updateRule",
    "archiveRule",
    "reviewRules",
    "closeDetail",
    "refreshDetail",
    "addAttachment",
    "openAttachment",
    "removeAttachment",
    "backDetail",
    "jumpDetail",
    "openLoop",
    "openOrchestrator",
    "loopMenu",
    "showLoad",
    "setView",
    "setLane",
    "toggleGroup",
    "filterMenu",
    "sortMenu",
    "setDetailTab",
    "stepDetail",
]

type RecordedCall = { name: string; args: unknown[] }

function createRecorder(overrides: Partial<BoardViewHandlers> = {}): {
    handlers: BoardViewHandlers
    calls: RecordedCall[]
} {
    const calls: RecordedCall[] = []
    const handlers: Record<string, (...args: unknown[]) => void> = {}
    for (const name of HANDLER_NAMES) {
        handlers[name] = (...args: unknown[]) => {
            calls.push({ name, args })
        }
    }
    return {
        calls,
        handlers: { ...handlers, ...overrides } as unknown as BoardViewHandlers,
    }
}

const richTask: BoardTask = {
    id: "T-0001",
    title: "Ready task",
    status: "ready",
    priority: 2,
    size: "M",
    risk: "risky",
    owner: "worker",
    blocked_reason: "waiting on review",
    acceptance: "Line one\nLine two",
    checkpoint: "Checkpoint notes",
    body: "Body notes",
    parent_id: "T-0000",
    lease_until: "2026-01-02T03:04:05Z",
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-02T00:00:00Z",
    completed_at: "2026-01-03T00:00:00Z",
    started_at: "started",
    integrated_at: "2026-01-04T00:00:00Z",
    branch: "task/ready",
    attempts: 3,
    sync_reference: "#24",
    touches: ["plugin/gui"],
    verify_required: true,
    verified: false,
    attachments: [
        {
            id: "att1",
            display_name: "notes.txt",
            media_type: "text/plain",
            byte_size: 2048,
            storage_path: ".fleet/attachments/notes.txt",
            sha256: "abc123",
        },
    ],
    deps: ["T-0000", "T-0009"],
    children: [{ id: "T-0003", title: "Child task", status: "ready" }],
    reviews: [{ verdict: "APPROVE", model_family: "primary", summary: "Looks good" }],
    verifications: [{ status: "PASS", evidence: "Tests pass" }],
    events: [{ at: "t0", kind: "created", actor: "worker" }, { kind: "claimed" }],
    review_count: 2,
    approvals: 1,
    lease_expired: true,
    delivery: {
        url: "https://example.test/pr/42",
        pull_request_number: 42,
        checks_state: "success",
        checks_passing: 2,
        checks_total: 3,
        checks_pending: 0,
        checks_failing: 1,
        review_state: "fleet_approved",
        merged: true,
        stack_parent_id: "T-0000",
        stack_order: 2,
        base_branch: "dev",
    },
}

const quietTask: BoardTask = {
    id: "T-0002",
    title: "Doing task",
    status: "doing",
    priority: 1,
    size: "S",
    risk: "standard",
}

const baseState: BoardState = {
    ...modelModule.initialBoardState(),
    version: 5,
    phase: "ready",
    directory: "/repo",
    initialized: true,
    loaded: true,
    sessionId: "ses_child",
    tasks: [richTask, quietTask],
    status: {
        paused: false,
        counts: { ready: 1, doing: 1, review: 0, blocked: 0, done: 0 },
        wip: { load: 1, max_load: 4, mode: "auto" },
        capacity: { reason: "ok" },
        needs_tick: true,
        reasons: ["dirty"],
        plugin_version: "0.8.23+abc1234-dirty",
        engine_version: "0.8.1",
        engine_protocol: 12,
    },
    loop: { session: "ses_child", running: true, parent: "ses_parent", ticks: 3, paused: false },
    detail: {
        id: "T-0001",
        task: richTask,
        history: ["T-0000"],
        loading: false,
        error: "",
    },
    rules: {
        open: true,
        rules: [
            {
                id: "R-0001",
                title: "Rule one",
                text: "Always test.",
                severity: "must",
                kind: "policy",
                enforcement: "command",
                check: "npm test",
                scope: ["plugin/gui"],
                source: "user",
                source_task: "T-0020",
                prevention_task: "T-0021",
                active: true,
            },
            { id: "R-0002", title: "Rule two" },
            { id: "R-0003", title: "Rule three", active: false },
        ],
        loading: false,
        error: "",
    },
}

function modelFor(overrides: Partial<BoardState> = {}): BoardModel {
    return modelModule.boardModel({ ...baseState, ...overrides }, 3)
}

const closedDetail = { ...modelModule.EMPTY_DETAIL, history: [] }
const closedRules = { open: false, rules: [], loading: false, error: "" }
const closedGlossary = { open: false, terms: [], loading: false, error: "" }

function boardModelFor(overrides: Partial<BoardState> = {}): BoardModel {
    return modelFor({ detail: closedDetail, rules: closedRules, glossary: closedGlossary, ...overrides })
}

function rulesModelFor(rules: BoardState["rules"]): BoardModel {
    return modelFor({ detail: closedDetail, rules, glossary: closedGlossary })
}

function glossaryModelFor(glossary: BoardState["glossary"]): BoardModel {
    return modelFor({ detail: closedDetail, rules: closedRules, glossary })
}

function forcedViewModel(): BoardModel {
    const state = {
        ...baseState,
        detail: closedDetail,
        rules: closedRules,
        glossary: closedGlossary,
        viewForced: true,
    }
    return modelModule.boardModel(state, 3)
}

function collectText(node: FakeUiNode | null | undefined): string[] {
    if (!node) return []
    const own = [
        typeof node.text === "string" ? node.text : "",
        typeof node.props.text === "string" ? node.props.text : "",
    ]
    return [...own, ...(node.children ?? []).flatMap((child) => collectText(child))].filter((text) => text.length > 0)
}

const detailModel = modelFor({ rules: closedRules, glossary: closedGlossary })
const boardModel = boardModelFor()
const rulesModel = rulesModelFor(baseState.rules)
const glossaryModel = glossaryModelFor({
    open: true,
    terms: [
        { term: "workspace", definition: "Shared root.", aliases: ["working directory"] },
        { term: "agent", definition: "Prompt file." },
        { term: "retired", definition: "Old meaning.", aliases: ["old"], status: "archived" },
    ],
    loading: false,
    error: "",
})

function eventFor(key: string): { kind: string; key: string } {
    return { kind: "press", key }
}

function uiNodes(node: FakeUiNode): FakeUiNode[] {
    return [node, ...(node.children ?? []).flatMap(uiNodes)]
}

function badgeTexts(node: FakeUiNode, taskId: string): Record<string, string[]> {
    const badges = uiNodes(node).filter((item) => String(item.props.key).startsWith("fleet-card-badge-"))
    return Object.fromEntries(
        badges
            .filter((badge) => String(badge.props.key).endsWith(taskId))
            .map((badge) => [
                String(badge.props.key),
                uiNodes(badge)
                    .map((child) => child.text)
                    .filter((text): text is string => typeof text === "string"),
            ]),
    )
}

function buttonNodes(node: FakeUiNode): FakeUiNode[] {
    const buttons = node.type === "button" ? [node] : []
    for (const child of node.children ?? []) buttons.push(...buttonNodes(child))
    return buttons
}

type ControlCase = {
    key: string
    handler: string
    model?: BoardModel
    detail?: boolean
    derivedArgs?: unknown[]
    derivedRule?: boolean
    derivedTrail?: { id: string; index: number }
    derivedAttachment?: boolean
}

function detailForTab(tab: string): BoardModel {
    return modelFor({
        rules: closedRules,
        glossary: closedGlossary,
        detail: { id: "T-0001", task: richTask, history: ["T-0000"], loading: false, error: "" },
        detailTab: tab,
    })
}

const detailFilesModel = detailForTab("files")
const detailActivityModel = detailForTab("activity")

const controls: readonly ControlCase[] = [
    { key: "fleet-refresh", handler: "refresh" },
    { key: "fleet-switch-view", handler: "switchView" },
    { key: "fleet-run", handler: "tick" },
    { key: "fleet-loop", handler: "loopMenu" },
    { key: "fleet-load", handler: "showLoad" },
    { key: "fleet-filter", handler: "filterMenu" },
    { key: "fleet-sort", handler: "sortMenu" },
    { key: "fleet-view-list", handler: "setView", derivedArgs: ["list"] },
    { key: "fleet-view-board", handler: "setView", derivedArgs: ["board"] },
    { key: "fleet-lane-all", handler: "setLane", derivedArgs: [""] },
    { key: "fleet-lane-ready", handler: "setLane", derivedArgs: ["ready"] },
    { key: "fleet-group-toggle-ready", handler: "toggleGroup", derivedArgs: ["ready"] },
    {
        key: "fleet-tag-ready",
        handler: "chooseColumnTags",
        model: boardModelFor({ tasks: [{ ...richTask, tags: ["core", "ui"] }, quietTask] }),
        derivedArgs: ["ready"],
    },
    { key: "fleet-sort-ready", handler: "chooseSort", derivedArgs: ["ready"] },
    { key: "fleet-sort-flip-ready", handler: "flipSort", derivedArgs: ["ready"] },
    {
        key: "fleet-pause",
        handler: "resume",
        model: boardModelFor({ status: { ...baseState.status, paused: true, paused_reason: "maintenance" } }),
    },
    { key: "fleet-add", handler: "add" },
    { key: "fleet-fleet-actions", handler: "fleetActions" },
    { key: "fleet-search", handler: "search" },
    { key: "fleet-clear-filter", handler: "clearFilter", model: boardModelFor({ filter: "worker" }) },
    { key: "fleet-card-T-0001", handler: "openTask", derivedArgs: ["T-0001"] },
    { key: "fleet-rules-refresh", handler: "refreshRules", model: rulesModel },
    { key: "fleet-rules-add", handler: "addRule", model: rulesModel },
    { key: "fleet-rules-review", handler: "reviewRules", model: rulesModel },
    { key: "fleet-rules-close", handler: "closeRules", model: rulesModel },
    { key: "fleet-glossary-refresh", handler: "refreshGlossary", model: glossaryModel },
    { key: "fleet-glossary-close", handler: "closeGlossary", model: glossaryModel },
    { key: "fleet-rule-update-R-0001", handler: "updateRule", model: rulesModel, derivedRule: true },
    { key: "fleet-rule-archive-R-0001", handler: "archiveRule", model: rulesModel, derivedRule: true },
    { key: "fleet-rule-source-task-R-0001", handler: "openLinkedTask", model: rulesModel, derivedArgs: ["T-0020"] },
    {
        key: "fleet-rule-prevention-task-R-0001",
        handler: "openLinkedTask",
        model: rulesModel,
        derivedArgs: ["T-0021"],
    },
    {
        key: "fleet-detail-meta-link-3",
        handler: "openLinkedTask",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0000"],
    },
    {
        key: "fleet-detail-link-dependencies-0",
        handler: "openLinkedTask",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0000"],
    },
    {
        key: "fleet-detail-link-dependencies-1",
        handler: "openLinkedTask",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0009"],
    },
    {
        key: "fleet-detail-link-children-0",
        handler: "openLinkedTask",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0003"],
    },
    { key: "fleet-detail-back", handler: "backDetail", model: detailModel, detail: true },
    { key: "fleet-detail-prev", handler: "stepDetail", model: detailModel, detail: true, derivedArgs: ["prev"] },
    { key: "fleet-detail-next", handler: "stepDetail", model: detailModel, detail: true, derivedArgs: ["next"] },
    { key: "fleet-detail-refresh", handler: "refreshDetail", model: detailModel, detail: true },
    {
        key: "fleet-detail-actions",
        handler: "taskActions",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0001"],
    },
    { key: "fleet-detail-close", handler: "closeDetail", model: detailModel, detail: true },
    {
        key: "fleet-detail-next-action",
        handler: "taskActions",
        model: detailModel,
        detail: true,
        derivedArgs: ["T-0001"],
    },
    {
        key: "fleet-detail-tab-reviews",
        handler: "setDetailTab",
        model: detailModel,
        detail: true,
        derivedArgs: ["reviews"],
    },
    {
        key: "fleet-detail-tab-activity",
        handler: "setDetailTab",
        model: detailModel,
        detail: true,
        derivedArgs: ["activity"],
    },
    {
        key: "fleet-detail-tab-files",
        handler: "setDetailTab",
        model: detailModel,
        detail: true,
        derivedArgs: ["files"],
    },
    { key: "fleet-attachment-add", handler: "addAttachment", model: detailFilesModel, detail: true },
    {
        key: "fleet-attachment-open-att1",
        handler: "openAttachment",
        model: detailFilesModel,
        detail: true,
        derivedAttachment: true,
    },
    {
        key: "fleet-attachment-remove-att1",
        handler: "removeAttachment",
        model: detailFilesModel,
        detail: true,
        derivedAttachment: true,
    },
    {
        key: "fleet-detail-trail-0",
        handler: "jumpDetail",
        model: detailActivityModel,
        detail: true,
        derivedTrail: { id: "T-0000", index: 0 },
    },
    {
        key: "fleet-detail-trail-1",
        handler: "jumpDetail",
        model: detailActivityModel,
        detail: true,
        derivedTrail: { id: "T-0001", index: 1 },
    },
    {
        key: "fleet-retry",
        handler: "refresh",
        model: boardModelFor({ loaded: true, error: "connection refused", notice: "retrying" }),
    },
    {
        key: "fleet-missing-check",
        handler: "refresh",
        model: boardModelFor({ fleetMissing: true, phase: "ready", loaded: false, tasks: [], status: null }),
    },
]

const cases: ContractCase<BoardUiSubject>[] = [
    {
        name: "memoizes the board root by model version and renders the desktop layout",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.deepEqual(rendered.memos, [{ key: "fleet-panel", version: `${baseState.version}:3` }])
            assert.equal(rendered.node.type, "col")
            assert.equal(rendered.node.props.key, "fleet-panel")
            assert.equal(rendered.node.props.pad, 16)
            assert.equal(rendered.node.props.scrollY, true)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.text, "Fleet board")
            assert.ok(findUiNode(rendered.node, "fleet-header"))
            assert.ok(findUiNode(rendered.node, "fleet-lanes"))
            assert.ok(findUiNode(rendered.node, "fleet-toolbar"))
            assert.ok(findUiNode(rendered.node, "fleet-list"))
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
            assert.ok(findUiNode(rendered.node, "fleet-footer-version"))
        },
    },
    {
        name: "memoizes the task detail overlay root by model version",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(detailModel, handlers)

            // Assert
            assert.deepEqual(rendered.memos, [{ key: "fleet-task-detail", version: `${baseState.version}:3` }])
            assert.equal(rendered.node.props.key, "fleet-detail")
        },
    },
    {
        name: "uses compact padding on a mobile placement",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(modelFor({ placement: "mobile" }), handlers)

            // Assert
            assert.equal(rendered.node.props.pad, 12)
        },
    },
    {
        name: "renders the loop chip, load label, and one footer version",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.text, "● Fleet loop running")
            assert.equal(findUiNode(rendered.node, "fleet-load")?.props.text, "▮▯▯▯ 1/4")
            assert.equal(
                findUiNode(rendered.node, "fleet-footer-version")?.text,
                "plugin 0.8.23+abc1234-dirty · engine 0.8.1 · protocol 12",
            )
            assert.equal(uiNodes(rendered.node).filter((node) => node.props.key === "fleet-footer-version").length, 1)
            assert.equal(findUiNode(rendered.node, "fleet-footer-sync"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-directory"), undefined)
        },
    },
    {
        name: "marks the paused notice with a warning title and Resume action",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ status: { ...baseState.status, paused: true } }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-notice-title")?.text, "Fleet loop paused.")
            assert.equal(findUiNode(rendered.node, "fleet-notice-title")?.props.color, "status-warn")
            assert.equal(findUiNode(rendered.node, "fleet-pause")?.props.text, "Resume")
            assert.equal(findUiNode(rendered.node, "fleet-run"), undefined)
        },
    },
    {
        name: "disables actions when the workspace directory is empty",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(modelFor({ directory: "" }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-add")?.props.disabled, true)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.text, "Fleet board")
        },
    },
    {
        name: "renders loading card without columns or footer",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                modelFor({
                    loaded: false,
                    status: null,
                    loop: null,
                    detail: { ...modelModule.EMPTY_DETAIL, history: [] },
                    rules: { open: false, rules: [], loading: false, error: "" },
                }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loading-title")?.text, "Loading")
            assert.equal(findUiNode(rendered.node, "fleet-loading-text")?.text, "Loading board…")
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-list"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-load"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-footer-version"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-run"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-add")?.props.disabled, true)
            assert.equal(findUiNode(rendered.node, "fleet-fleet-actions")?.props.text, "Fleet actions")
            assert.equal(findUiNode(rendered.node, "fleet-refresh")?.props.minH, 40)
        },
    },
    {
        name: "renders empty columns in board view",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ displayView: "board" }), handlers)

            // Assert
            assert.equal(modelModule.BOARD_COLUMNS.length, 7)
            assert.equal(findUiNode(rendered.node, "fleet-card-T-0001")?.props.key, "fleet-card-T-0001")
            assert.equal(findUiNode(rendered.node, "fleet-empty-blocked")?.text, "No tasks")
            assert.equal(findUiNode(rendered.node, "fleet-column-count-blocked")?.text, "0")
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready"), undefined)
        },
    },
    {
        name: "omits the whole chip for a missing, empty, or whitespace-only size, risk, or priority",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const blanks = [undefined, "", "   "]
            const tasks = blanks.map((blank, index) => ({
                ...quietTask,
                id: `T-020${index}`,
                title: `Blank ${index}`,
                status: "ready",
                size: blank as unknown as string,
                risk: blank as unknown as string,
                priority: undefined as unknown as number,
            }))
            const model = boardModelFor({ tasks })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            for (const task of tasks) {
                const top = findUiNode(rendered.node, `fleet-card-top-${task.id}`)
                assert.deepEqual(
                    top?.children?.map((child) => child.props.key),
                    [`fleet-card-glyph-${task.id}`, `fleet-card-title-${task.id}`],
                )
            }
        },
    },
    {
        name: "keeps chip order size, risk, priority when every chip has text",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const top = findUiNode(rendered.node, "fleet-card-top-T-0001")
            assert.deepEqual(
                top?.children?.map((child) => child.props.key),
                [
                    "fleet-card-glyph-T-0001",
                    "fleet-card-title-T-0001",
                    "fleet-card-badge-size-T-0001",
                    "fleet-card-badge-priority-T-0001",
                ],
            )
            assert.deepEqual(
                findUiNode(rendered.node, "fleet-card-meta-T-0001")?.children?.map((child) => child.props.key),
                [
                    "fleet-card-id-T-0001",
                    "fleet-card-rail-T-0001",
                    "fleet-card-change-request-T-0001",
                    "fleet-card-status-T-0001",
                    "fleet-card-deps-T-0001",
                    "fleet-card-badge-risk-T-0001",
                ],
            )
        },
    },
    {
        name: "renders factored card flags for owner, reviews, delivery, and stack without duplicating metadata",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(
                findUiNode(rendered.node, "fleet-card-flags-T-0001")?.text,
                "worker · review 1/2 · lease expired · integrated · CI success · review approved · base dev · stack T-0000 #2",
            )
        },
    },
    {
        name: "maps engine delivery failure states to danger stages before a mergeable flag",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const blockedTask: BoardTask = {
                ...richTask,
                delivery: {
                    ...richTask.delivery,
                    merged: false,
                    checks_state: "failure",
                    review_state: "fleet_blocked",
                    mergeable: "MERGEABLE",
                    merge_state: "BLOCKED",
                },
            }
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                tasks: [blockedTask, quietTask],
                detail: { id: "T-0001", task: blockedTask, history: [], loading: false, error: "" },
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-ci")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-review")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-merge")?.props.color, "status-danger")
        },
    },
    {
        name: "gives backlog its own next action instead of ready start copy",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const backlogTask: BoardTask = { ...richTask, status: "backlog", blocked_reason: undefined }
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                tasks: [backlogTask, quietTask],
                detail: { id: "T-0001", task: backlogTask, history: [], loading: false, error: "" },
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-next-title")?.text, "Backlog")
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-next-text")?.text,
                "Move this task to ready when work can begin.",
            )
        },
    },
    {
        name: "marks the Fleet loop chip loading and disabled while restarting",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ restarting: true }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.disabled, true)
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.loading, true)
        },
    },
    {
        name: "shows tick progress on the Fleet loop chip without a ready notice",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const noReady = boardModelFor({
                tasks: [quietTask],
                status: {
                    ...baseState.status,
                    counts: { ready: 0, doing: 1, review: 0, blocked: 0, done: 0 },
                },
                busy: true,
            })

            // Act
            const rendered = subject.render(noReady, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-notice"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.disabled, true)
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.loading, true)
        },
    },
    {
        name: "renders compact desktop icon controls at square 40px targets",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({ placement: "popup", width: 360 })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            for (const key of ["fleet-refresh", "fleet-switch-view", "fleet-fleet-actions", "fleet-add"]) {
                assert.equal(findUiNode(rendered.node, key)?.props.minH, 40, key)
                assert.equal(findUiNode(rendered.node, key)?.props.minW, 40, key)
            }
        },
    },
    {
        name: "renders humanized review labels in card flags",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const approvedTask = {
                ...quietTask,
                id: "T-0004",
                title: "Approved task",
                status: "ready",
                delivery: { checks_state: "success", review_state: "fleet_approved" },
            }
            const blockedTask = {
                ...quietTask,
                id: "T-0005",
                title: "Blocked task",
                status: "ready",
                delivery: { checks_state: "failure", review_state: "fleet_blocked" },
            }
            const board = boardModelFor({ tasks: [approvedTask, blockedTask, quietTask] })

            // Act
            const rendered = subject.render(board, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-card-flags-T-0004")?.text, "CI success · review approved")
            assert.equal(findUiNode(rendered.node, "fleet-card-flags-T-0005")?.text, "CI failure · review blocked")
        },
    },
    {
        name: "renders a humanized review label in the detail review stage",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const blockedTask = {
                ...quietTask,
                id: "T-0005",
                title: "Blocked task",
                status: "ready",
                delivery: { checks_state: "failure", review_state: "fleet_blocked" },
            }
            const detail = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                tasks: [blockedTask, quietTask],
                detail: { id: "T-0005", task: blockedTask, history: [], loading: false, error: "" },
            })

            // Act
            const rendered = subject.renderDetail(detail, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-review")?.text, "blocked")
        },
    },
    {
        name: "includes per-lane tags in filter detail and keeps filtered lanes visible with no matches",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                tasks: [
                    { ...richTask, status: "ready", tags: ["core"], blocked_reason: undefined },
                    { ...quietTask, status: "doing", tags: ["bug"] },
                ],
                tagFilters: { board: ["core"], lanes: { doing: ["bug"] } },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.match(String(findUiNode(rendered.node, "fleet-filter-query")?.text), /Tags: #core/)
            assert.match(String(findUiNode(rendered.node, "fleet-filter-query")?.text), /In progress: #bug/)
            assert.ok(findUiNode(rendered.node, "fleet-group-toggle-doing"))
            assert.equal(findUiNode(rendered.node, "fleet-empty-doing")?.text, "No matches")
        },
    },
    {
        name: "keeps each semantic risk tone visually distinct",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const tasks = ["risky", "standard", "trivial", "high"].map((risk, index) => ({
                ...quietTask,
                id: `T-010${index}`,
                title: `Risk ${risk}`,
                status: "ready",
                risk,
            }))
            const model = boardModelFor({ tasks })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0100")?.text, "risky")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0100")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0101")?.text, "standard")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0101")?.props.color, "status-info")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0102")?.text, "trivial")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0102")?.props.color, "status-success")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0103")?.text, "high")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0103")?.props.color, "text-weak")
        },
    },
    {
        name: "gives every host text node a semantic token or hex color, never a CSS variable",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const tasks = ["risky", "standard", "trivial", "unclassified"].map((risk, index) => ({
                ...quietTask,
                id: `T-03${index}`,
                title: "Tones",
                status: "ready",
                size: "S",
                risk,
                priority: index,
            }))
            const model = boardModelFor({ tasks: tasks })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            const colors = uiNodes(rendered.node)
                .map((item) => item.props.color)
                .filter((color): color is string => typeof color === "string")
            assert.ok(colors.length > 0)
            assert.deepEqual(
                colors.filter((color) => !/^(#[0-9a-fA-F]{6,8}|[a-z]+(-[a-z]+)+)$/.test(color)),
                [],
            )
        },
    },
    {
        name: "renders no chip for blank, invisible, or missing size, risk, and priority",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const invisible = "\u200b\ufeff\u2060"
            const tasks = [
                { id: "T-0200", size: invisible, risk: "\u00a0 ", priority: Number.NaN },
                { id: "T-0201", size: undefined, risk: invisible + "risky", priority: 0 },
                { id: "T-0202", size: "S", risk: "", priority: undefined },
            ].map((fields) => ({ ...quietTask, title: "Chips", status: "ready", ...fields }))
            const model = boardModelFor({ tasks: tasks as never })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.deepEqual(badgeTexts(rendered.node, "T-0200"), {})
            assert.deepEqual(badgeTexts(rendered.node, "T-0201"), {
                "fleet-card-badge-risk-T-0201": ["risky"],
                "fleet-card-badge-priority-T-0201": ["P0"],
            })
            assert.deepEqual(badgeTexts(rendered.node, "T-0202"), { "fleet-card-badge-size-T-0202": ["S"] })
        },
    },
    {
        name: "renders refreshing error banner and notice message",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                boardModelFor({ loaded: true, refreshing: true, error: "connection refused", notice: "retrying" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loading"), undefined)
            assert.ok(findUiNode(rendered.node, "fleet-error-banner"))
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.text, "connection refused")
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-retry")?.props.text, "Retry")
            assert.equal(findUiNode(rendered.node, "fleet-notice-message")?.text, "retrying")
            assert.equal(String(findUiNode(rendered.node, "fleet-load")?.props.text).includes("1/4"), true)
        },
    },
    {
        name: "renders rules loading state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                rulesModelFor({ open: true, rules: [], loading: true, error: "" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-rules-loading")?.text, "Loading rules…")
            assert.equal(findUiNode(rendered.node, "fleet-rules-refresh")?.props.loading, true)
        },
    },
    {
        name: "renders rules error state without the empty message",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                rulesModelFor({ open: true, rules: [], loading: false, error: "rules down" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-rules-error")?.text, "rules down")
            assert.equal(findUiNode(rendered.node, "fleet-rules-empty"), undefined)
        },
    },
    {
        name: "renders rules empty state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                rulesModelFor({ open: true, rules: [], loading: false, error: "" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-rules-empty")?.text, "No project rules.")
        },
    },
    {
        name: "renders populated rules rows with optional rule text",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(rulesModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-rule-title-R-0001")?.text, "Rule one")
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0001")?.text, "Always test.")
            assert.equal(findUiNode(rendered.node, "fleet-rule-enforcement-R-0001")?.text, "command")
            assert.equal(findUiNode(rendered.node, "fleet-rule-archived-R-0001"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rule-scope-R-0001")?.text, "plugin/gui")
            assert.equal(findUiNode(rendered.node, "fleet-rule-scope-R-0002")?.text, "repo-wide")
            assert.equal(findUiNode(rendered.node, "fleet-rule-check-R-0001")?.text, "check: npm test")
            assert.equal(findUiNode(rendered.node, "fleet-rule-check-R-0002"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rule-source-R-0001")?.text, "source: user")
            assert.equal(findUiNode(rendered.node, "fleet-rule-source-R-0002"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rule-source-task-R-0001")?.props.text, "from T-0020")
            assert.equal(
                findUiNode(rendered.node, "fleet-rule-prevention-task-R-0001")?.props.text,
                "prevention T-0021",
            )
            assert.equal(findUiNode(rendered.node, "fleet-rule-archived-R-0003")?.text, "archived")
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0002"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rules-title")?.props.size, 16)
            assert.equal(findUiNode(rendered.node, "fleet-rules-title")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-rule-id-R-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-rule-id-R-0001")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-rule-id-R-0001")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0001")?.props.size, 14)
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0001")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-rules-panel")?.props.gap, 16)
            assert.equal(findUiNode(rendered.node, "fleet-rules-panel")?.props.border, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rules-panel")?.props.pad, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rule-R-0001")?.props.gap, 4)
            assert.equal(findUiNode(rendered.node, "fleet-rule-R-0001")?.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-rule-R-0001")?.props.radius, 8)
            assert.equal(findUiNode(rendered.node, "fleet-rule-R-0001")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-rules-header")?.props.gap, 8)
        },
    },
    {
        name: "renders glossary loading state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                glossaryModelFor({ open: true, terms: [], loading: true, error: "" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-glossary-loading")?.text, "Loading glossary…")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-refresh")?.props.loading, true)
            assert.ok(findUiNode(rendered.node, "fleet-glossary-close"))
        },
    },
    {
        name: "renders glossary error state without the empty message",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                glossaryModelFor({ open: true, terms: [], loading: false, error: "glossary down" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-glossary-error")?.text, "glossary down")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-empty"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-refresh")?.props.loading, false)
        },
    },
    {
        name: "renders glossary empty state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                glossaryModelFor({ open: true, terms: [], loading: false, error: "" }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-glossary-empty")?.text, "No glossary terms recorded.")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0"), undefined)
        },
    },
    {
        name: "renders populated glossary terms with definitions and omitted aliases",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(glossaryModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-glossary-title")?.text, "Project glossary")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-term")?.text, "agent")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-definition")?.text, "Prompt file.")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-avoid"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-1-term")?.text, "workspace")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-1-definition")?.text, "Shared root.")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-1-avoid")?.text, "avoid: working directory")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-1-avoid")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.gap, 16)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.border, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.pad, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.gap, 4)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.radius, 8)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-header")?.props.gap, 8)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-2"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-add"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-update"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-archive"), undefined)
            assert.ok(findUiNode(rendered.node, "fleet-glossary-refresh"))
            assert.ok(findUiNode(rendered.node, "fleet-glossary-close"))
        },
    },
    {
        name: "renders detail loading state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(
                modelFor({ detail: { id: "T-0002", task: null, history: [], loading: true, error: "" } }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.text, "T-0002")
            assert.equal(findUiNode(rendered.node, "fleet-detail-loading")?.text, "Loading task…")
            assert.equal(findUiNode(rendered.node, "fleet-detail-back")?.props.disabled, true)
            assert.equal(findUiNode(rendered.node, "fleet-detail-refresh")?.props.loading, true)
            assert.equal(findUiNode(rendered.node, "fleet-detail-status"), undefined)
        },
    },
    {
        name: "renders detail error state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(
                modelFor({ detail: { id: "T-0002", task: null, history: [], loading: false, error: "detail failed" } }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-error")?.text, "detail failed")
            assert.equal(findUiNode(rendered.node, "fleet-detail-loading"), undefined)
        },
    },
    {
        name: "renders populated detail overview with stages, next action, properties, and acceptance",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(detailModel, handlers)

            // Assert
            const text = (key: string) => findUiNode(rendered.node, key)?.text
            assert.equal(text("fleet-detail-status"), "Ready")
            assert.equal(findUiNode(rendered.node, "fleet-detail-chip-priority"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-review-summary"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-change-request")?.text, "#42")
            assert.deepEqual(
                findUiNode(rendered.node, "fleet-detail-header")?.children?.map((child) => child.props.key),
                [
                    "fleet-detail-back",
                    "fleet-detail-prev",
                    "fleet-detail-next",
                    "fleet-detail-change-request",
                    "fleet-detail-refresh",
                    "fleet-detail-actions",
                    "fleet-detail-close",
                ],
            )
            assert.equal(text("fleet-detail-stage-work"), "Work")
            assert.equal(text("fleet-detail-stage-ci"), "CI")
            assert.equal(text("fleet-detail-stage-review"), "Review")
            assert.equal(text("fleet-detail-stage-merge"), "Merge")
            assert.equal(text("fleet-detail-stage-value-work"), "Ready")
            assert.equal(text("fleet-detail-stage-value-ci"), "2/3 success")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-ci")?.props.color, "status-success")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-review")?.props.color, "status-success")
            assert.equal(text("fleet-detail-stage-value-review"), "1/2 approvals · verification required")
            assert.equal(text("fleet-detail-stage-value-merge"), "Merged")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-card-ci")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-marker-ci")?.text, "●")
            assert.equal(text("fleet-detail-next-title"), "Ready to start")
            assert.equal(text("fleet-detail-next-text"), "Claim this task to begin work.")
            assert.equal(findUiNode(rendered.node, "fleet-detail-next-action")?.props.text, "Task actions")
            assert.equal(findUiNode(rendered.node, "fleet-detail-next-action")?.props.variant, "contrast")
            assert.equal(text("fleet-detail-tab-label-overview"), "Overview")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-overview")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-overview")?.props.weight, 600)
            for (const tab of ["reviews", "activity", "files"]) {
                const node = findUiNode(rendered.node, `fleet-detail-tab-${tab}`)
                assert.equal(node?.props.minH, 40, tab)
                assert.equal(node?.props.minW, 40, tab)
            }
            assert.equal(text("fleet-detail-tab-label-reviews"), "Reviews")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-reviews")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-reviews")?.props.weight, 400)
            assert.equal(text("fleet-detail-tab-label-activity"), "Activity")
            assert.equal(text("fleet-detail-tab-label-files"), "Files")
            assert.ok(findUiNode(rendered.node, "fleet-detail-properties"))
            assert.equal(text("fleet-detail-properties-heading"), "Properties")
            assert.deepEqual(
                findUiNode(rendered.node, "fleet-detail-meta-row-0")?.children?.map((child) => child.props.key),
                ["fleet-detail-meta-0", "fleet-detail-meta-1"],
            )
            assert.deepEqual(
                findUiNode(rendered.node, "fleet-detail-meta-row-1")?.children?.map((child) => child.props.key),
                ["fleet-detail-meta-2", "fleet-detail-meta-3"],
            )
            const pair = (index: number) => [
                text(`fleet-detail-meta-label-${index}`),
                text(`fleet-detail-meta-value-${index}`),
            ]
            assert.deepEqual(pair(0), ["Priority", "P2"])
            assert.deepEqual(pair(4), ["Owner", "worker"])
            assert.deepEqual(pair(5), ["Lease", "2026-01-02 03:04:05"])
            assert.equal(text("fleet-detail-touch-0"), "• plugin/gui")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-link-3")?.props.text, "T-0000")
            assert.equal(text("fleet-detail-line-description-0"), "Body notes")
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-link-dependencies-0")?.props.text,
                "T-0000 · T-0000 (unknown)",
            )
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-link-children-0")?.props.text,
                "T-0003 · Child task (ready)",
            )
            assert.equal(text("fleet-detail-section-acceptance"), "Acceptance criteria")
            assert.equal(text("fleet-detail-line-acceptance-0"), "Line one")
            assert.equal(text("fleet-detail-line-acceptance-1"), "Line two")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-attachments"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.size, 25)
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.lineHeight, 30)
            assert.equal(findUiNode(rendered.node, "fleet-detail-status")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-detail-status")?.props.lineHeight, 18)
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-value-0")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-value-0")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-value-2")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-detail-status")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.gap, 16)
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.pad, 16)
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.border, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-body")?.props.gap, 16)
        },
    },
    {
        name: "renders populated detail reviews tab",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detail: { id: "T-0001", task: richTask, history: ["T-0000"], loading: false, error: "" },
                detailTab: "reviews",
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-reviews")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-reviews")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-label-overview")?.props.color, "text-weak")
            assert.ok(findUiNode(rendered.node, "fleet-detail-section-reviews"))
            assert.ok(findUiNode(rendered.node, "fleet-detail-section-verification"))
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-description"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-properties"), undefined)
        },
    },
    {
        name: "renders populated detail activity tab with trail links",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detail: { id: "T-0001", task: richTask, history: ["T-0000"], loading: false, error: "" },
                detailTab: "activity",
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.ok(findUiNode(rendered.node, "fleet-detail-section-checkpoint"))
            assert.ok(findUiNode(rendered.node, "fleet-detail-section-events"))
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail-0")?.props.text, "T-0000 · T-0000")
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail-1")?.props.text, "T-0001 · Ready task")
            assert.equal(findUiNode(rendered.node, "fleet-detail-properties"), undefined)
        },
    },
    {
        name: "renders populated detail files tab with delivery and attachments",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detail: { id: "T-0001", task: richTask, history: ["T-0000"], loading: false, error: "" },
                detailTab: "files",
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.text, "Remote sync")
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-sync-0")?.text, "#24")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-files")?.text, "Files")
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-files-0")?.text, "• plugin/gui")
            assert.equal(findUiNode(rendered.node, "fleet-attachment-name-att1")?.text, "notes.txt")
            assert.equal(findUiNode(rendered.node, "fleet-attachment-meta-att1")?.text, "text/plain · 2.0 KiB")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-attachments")?.text, "Attachments")
            assert.equal(findUiNode(rendered.node, "fleet-attachment-add")?.props.text, "Add attachment")
            assert.equal(findUiNode(rendered.node, "fleet-detail-properties"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-description-0"), undefined)
        },
    },
    {
        name: "renders empty reviews state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const sparse = {
                id: "T-0009",
                title: "Sparse task",
                status: "ready",
                priority: 3,
                size: "S",
                risk: "trivial",
            }
            const reviewsModel = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                tasks: [sparse],
                detail: { id: "T-0009", task: sparse, history: [], loading: false, error: "" },
                detailTab: "reviews",
            })

            // Act
            const reviewsRendered = subject.renderDetail(reviewsModel, handlers)

            // Assert
            assert.equal(findUiNode(reviewsRendered.node, "fleet-detail-reviews-empty")?.text, "No reviews recorded.")
        },
    },
    {
        name: "replaces the board region with rules when detail is closed",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(rulesModel, handlers)

            // Assert
            assert.ok(findUiNode(rendered.node, "fleet-rules-panel"))
            assert.equal(findUiNode(rendered.node, "fleet-detail"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
        },
    },
    {
        name: "replaces the board region with glossary when detail is closed",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(glossaryModel, handlers)

            // Assert
            assert.ok(findUiNode(rendered.node, "fleet-glossary-panel"))
            assert.ok(findUiNode(rendered.node, "fleet-fleet-actions"))
            assert.equal(findUiNode(rendered.node, "fleet-rules-panel"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
        },
    },
    {
        name: "wraps rules content inside its containers",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = rulesModelFor({
                open: true,
                rules: baseState.rules.rules,
                loading: false,
                error: "",
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(model.rules?.rules.length, 3)
            assert.ok(findUiNode(rendered.node, "fleet-rules-panel"))
            assert.equal(findUiNode(rendered.node, "fleet-rule-R-0001")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-rule-header-R-0001")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-rule-header-R-0001")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-rule-chips-R-0001")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0001")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-rule-text-R-0001")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-rule-check-R-0001")?.props.w, "full")
        },
    },
    {
        name: "wraps glossary content inside its containers",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const glossary = {
                open: true,
                terms: [
                    {
                        term: "a long glossary term that needs to wrap",
                        definition: "A long definition that explains the term without overflowing a narrow panel.",
                        aliases: ["a long avoided alias that also needs to wrap"],
                    },
                ],
                loading: false,
                error: "",
            }

            // Act
            const rendered = subject.render(glossaryModelFor(glossary), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-panel")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-header")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-header")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-header")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-header")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-term")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-term")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-term")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-term")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-definition")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-definition")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-definition")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-definition")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-avoid")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-avoid")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-avoid")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-glossary-term-0-avoid")?.props.minW, 0)
        },
    },
    {
        name: "renders description lines and touches on the overview tab",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detail: {
                    id: "T-0009",
                    history: [],
                    loading: false,
                    error: "",
                    task: {
                        id: "T-0009",
                        title: "Sparse task",
                        status: "ready",
                        priority: 3,
                        body: "First paragraph\n\nSecond paragraph",
                        checkpoint: "unstamped note\n[2026-01-02T03:04:05Z] Stamped note",
                        touches: ["a.ts", "b.ts"],
                    },
                },
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            const text = (key: string) => findUiNode(rendered.node, key)?.text
            assert.deepEqual(
                [0, 1, 2].map((index) => text(`fleet-detail-line-description-${index}`)),
                ["First paragraph", " ", "Second paragraph"],
            )
            assert.deepEqual([text("fleet-detail-touch-0"), text("fleet-detail-touch-1")], ["• a.ts", "• b.ts"])
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-acceptance"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-dependencies"), undefined)
        },
    },
    {
        name: "renders checkpoint entries on the activity tab",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detailTab: "activity",
                detail: {
                    id: "T-0009",
                    history: [],
                    loading: false,
                    error: "",
                    task: {
                        id: "T-0009",
                        title: "Sparse task",
                        status: "ready",
                        priority: 3,
                        checkpoint: "unstamped note\n[2026-01-02T03:04:05Z] Stamped note",
                    },
                },
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            const text = (key: string) => findUiNode(rendered.node, key)?.text
            assert.deepEqual(
                [0, 1].map((index) => [
                    text(`fleet-detail-checkpoint-time-${index}`),
                    text(`fleet-detail-checkpoint-line-${index}-0`),
                ]),
                [
                    ["No timestamp", "unstamped note"],
                    ["2026-01-02 03:04:05", "Stamped note"],
                ],
            )
        },
    },
    {
        name: "wraps detail content inside its container",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                rules: closedRules,
                glossary: closedGlossary,
                detail: { id: "T-0001", task: richTask, history: ["T-0000"], loading: false, error: "" },
                detailTab: "files",
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.shrink, true)
            const header = findUiNode(rendered.node, "fleet-detail-header")
            assert.equal(header?.props.wrap, true)
            assert.equal(header?.props.minW, 0)
            assert.deepEqual(
                header?.children?.map((node) => node.props.key),
                [
                    "fleet-detail-back",
                    "fleet-detail-prev",
                    "fleet-detail-next",
                    "fleet-detail-change-request",
                    "fleet-detail-refresh",
                    "fleet-detail-actions",
                    "fleet-detail-close",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.wrap, true)
            for (const action of ["back", "prev", "next", "refresh", "actions", "close"]) {
                assert.equal(findUiNode(rendered.node, `fleet-detail-${action}`)?.props.shrink, false)
            }
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-att1")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-att1")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-path-att1")?.props.wrap, true)
        },
    },
    {
        name: "renders an empty selected list lane with its empty label",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({ lane: "done", tasks: [richTask, quietTask] })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.ok(findUiNode(rendered.node, "fleet-list"))
            assert.equal(findUiNode(rendered.node, "fleet-empty-done")?.text, "No tasks")
            assert.equal(findUiNode(rendered.node, "fleet-card-T-0001"), undefined)
        },
    },
    {
        name: "wraps missing-board text inside a full-width centered container",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                fleetMissing: true,
                phase: "ready",
                loaded: false,
                tasks: [],
                status: null,
                detail: { ...modelModule.EMPTY_DETAIL, history: [] },
                rules: { open: false, rules: [], loading: false, error: "" },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            const missing = findUiNode(rendered.node, "fleet-missing")
            assert.equal(missing?.props.w, "full")
            assert.equal(missing?.props.minW, 0)
            assert.equal(missing?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-missing-title")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-missing-title")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-missing-workspace")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-missing-detail")?.props.wrap, true)
        },
    },
    {
        name: "renders an error card with Retry and no board list",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                boardModelFor({ loaded: false, phase: "error", error: "connection refused", status: null, tasks: [] }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loading"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-error-title")?.text, "Error")
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.text, "connection refused")
            assert.equal(findUiNode(rendered.node, "fleet-retry")?.props.text, "Retry")
            assert.equal(findUiNode(rendered.node, "fleet-list"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-error-banner"), undefined)
        },
    },
    {
        name: "shows the active filter query and match count with a clear control",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ filter: "worker" }), handlers)

            // Assert
            const status = findUiNode(rendered.node, "fleet-filter-status")
            assert.equal(status?.props.wrap, true)
            assert.equal(status?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-filter-query")?.text, "Search: worker")
            assert.equal(findUiNode(rendered.node, "fleet-filter-count")?.text, "1 match")
            assert.equal(findUiNode(rendered.node, "fleet-clear-filter")?.props.text, "Clear filters")
            assert.equal(findUiNode(rendered.node, "fleet-filter")?.props.text, "Filter")
            assert.equal(findUiNode(rendered.node, "fleet-filter")?.props.pressed, true)
            assert.equal(findUiNode(rendered.node, "fleet-search")?.props.text, "Search")
        },
    },
    {
        name: "renders no-match card with Clear filters",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ filter: "missing" }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-no-match-title")?.text, "No matches")
            assert.equal(
                findUiNode(rendered.node, "fleet-no-match-text")?.text,
                "No tasks match. Adjust the filter or search to see more tasks.",
            )
            assert.equal(findUiNode(rendered.node, "fleet-clear-filter")?.props.text, "Clear filters")
            assert.equal(findUiNode(rendered.node, "fleet-filter-status"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-group-ready"), undefined)
        },
    },
    {
        name: "disables the view switch and labels the current forced popup mode",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(forcedViewModel(), handlers)

            // Assert
            const switchView = findUiNode(rendered.node, "fleet-switch-view")
            assert.equal(switchView?.props.text, "Popup only")
            assert.equal(switchView?.props.disabled, true)
        },
    },
    {
        name: "applies reviewed board metadata hierarchy and single-row lane strip",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.size, 20)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.lineHeight, 24)
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.text, "● Fleet loop running")
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.minH, 40)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.lineHeight, 18)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.size, 14)
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.lineHeight, 20)
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-card-reason-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-group-toggle-ready")?.props.text, "▾ Ready 1")
            const lanes = findUiNode(rendered.node, "fleet-lanes")
            assert.equal(lanes?.props.wrap, false)
            assert.equal(lanes?.props.scrollX, true)
            assert.equal(lanes?.props.clip, true)
            assert.equal(lanes?.props.minW, 0)
            assert.equal(lanes?.props.shrink, false)
            assert.equal(lanes?.props.gap, 8)
            assert.deepEqual(
                lanes?.children?.map((child) => child.props.key),
                [
                    "fleet-lane-all",
                    "fleet-lane-doing",
                    "fleet-lane-review",
                    "fleet-lane-blocked",
                    "fleet-lane-ready",
                    "fleet-lane-backlog",
                    "fleet-lane-done",
                    "fleet-lane-cancelled",
                    "fleet-lane-archived",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-lane-archived-label")?.text, "Archived")
            assert.equal(findUiNode(rendered.node, "fleet-lane-archived")?.type, "row")
            assert.ok(findUiNode(rendered.node, "fleet-footer"))
            assert.equal(findUiNode(rendered.node, "fleet-footer-sync"), undefined)
            assert.equal(
                findUiNode(rendered.node, "fleet-footer-version")?.text,
                "plugin 0.8.23+abc1234-dirty · engine 0.8.1 · protocol 12",
            )
        },
    },
    {
        name: "keeps reviewed header and toolbar actions with one primary action",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const header = findUiNode(rendered.node, "fleet-header")
            assert.deepEqual(
                header?.children?.map((button) => button.props.key),
                [
                    "fleet-title",
                    "fleet-loop",
                    "fleet-load",
                    "fleet-refresh",
                    "fleet-switch-view",
                    "fleet-fleet-actions",
                    "fleet-add",
                ],
            )
            const toolbar = findUiNode(rendered.node, "fleet-toolbar")
            assert.deepEqual(
                toolbar?.children?.map((button) => button.props.key),
                ["fleet-search", "fleet-filter", "fleet-sort", "fleet-view-list", "fleet-view-board"],
            )
            const notice = findUiNode(rendered.node, "fleet-notice")
            assert.equal(notice?.props.wrap, true)
            const buttons = buttonNodes(rendered.node)
            assert.equal(buttons.filter((button) => button.props.variant === "contrast").length, 1)
            assert.equal(findUiNode(rendered.node, "fleet-run")?.props.variant, "contrast")
            assert.equal(findUiNode(rendered.node, "fleet-refresh")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-switch-view")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-add")?.props.variant, "neutral")
            assert.equal(findUiNode(rendered.node, "fleet-fleet-actions")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-search")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-fleet-actions")?.props.text, "Fleet actions")
            assert.equal(findUiNode(rendered.node, "fleet-run")?.props.minH, 40)
        },
    },
    {
        name: "hides tag controls and card chips when no task has tags and no tag filter is active",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-tag-filter"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-tag-ready"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0002"), undefined)
        },
    },
    {
        name: "renders tag line only on tagged cards",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({ tasks: [{ ...richTask, tags: ["core", "ui"] }, quietTask] })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-tag-ready")?.props.text, "#")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.text, "#core #ui")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.wrap, false)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0002"), undefined)
        },
    },
    {
        name: "shows active tag filters in the filter button",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                tasks: [quietTask],
                tagFilters: { board: ["alpha", "beta"], lanes: { ready: ["core"] } },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-filter")?.props.text, "Filter 2")
            assert.equal(findUiNode(rendered.node, "fleet-filter")?.props.pressed, true)
            assert.equal(findUiNode(rendered.node, "fleet-no-match-title")?.text, "No matches")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0002"), undefined)
        },
    },
    {
        name: "shows no-match card when tag filters exclude all tasks",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                tasks: [{ ...quietTask, id: "T-0003", status: "ready", title: "Ready tagged", tags: ["alpha"] }],
                tagFilters: { board: ["missing"], lanes: {} },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-no-match-title")?.text, "No matches")
            assert.equal(findUiNode(rendered.node, "fleet-card-T-0003"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready"), undefined)
        },
    },
    {
        name: "keeps loop and orchestrator actions out of the header for a loop parent outside the current session",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                sessionId: "ses_main",
                loop: { session: "ses_loop", parent: "ses_orchestrator", running: true, paused: false, ticks: 0 },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            const header = findUiNode(rendered.node, "fleet-header")
            assert.deepEqual(
                header?.children?.map((child) => child.props.key),
                [
                    "fleet-title",
                    "fleet-loop",
                    "fleet-load",
                    "fleet-refresh",
                    "fleet-switch-view",
                    "fleet-fleet-actions",
                    "fleet-add",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-open-loop"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-orchestrator"), undefined)
        },
    },
    {
        name: "keeps loop and orchestrator actions out of the header inside the Fleet loop",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                sessionId: "ses_main",
                loop: { session: "ses_main", parent: "ses_orchestrator", running: true, paused: false, ticks: 0 },
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loop")?.props.text, "● Fleet loop running")
            assert.equal(findUiNode(rendered.node, "fleet-open-loop"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-orchestrator"), undefined)
        },
    },
    {
        name: "renders the Fleet loop chip with running state",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const chip = findUiNode(rendered.node, "fleet-loop")
            assert.equal(chip?.type, "button")
            assert.equal(chip?.props.text, "● Fleet loop running")
            assert.equal(chip?.props.minH, 40)
        },
    },
    {
        name: "disables notice actions when the board cannot act",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ busy: true }), handlers)

            // Assert
            const run = findUiNode(rendered.node, "fleet-run")
            assert.equal(run?.props.disabled, true)
            assert.equal(run?.props.loading, true)
        },
    },
    {
        name: "shows Run tick disabled and loading while a tick is busy",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ busy: true }), handlers)

            // Assert
            const run = findUiNode(rendered.node, "fleet-run")
            assert.equal(run?.props.disabled, true)
            assert.equal(run?.props.loading, true)
        },
    },
    {
        name: "pins documented board lanes, canonical Fleet loop copy, and no banned aliases",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const board = subject.render(boardModelFor(), handlers)
            const texts = collectText(board.node)

            // Assert
            assert.ok(texts.some((text) => text.startsWith("In progress ")))
            for (const label of ["Fleet board", "Run tick", "List", "Board", "Archived", "Fleet actions"]) {
                assert.ok(texts.includes(label), `missing documented label ${label}`)
            }
            assert.equal(findUiNode(board.node, "fleet-loop")?.props.text, "● Fleet loop running")
            for (const text of texts) {
                assert.equal(/loop session|background loop|inbox/i.test(text), false, `banned copy: ${text}`)
            }
        },
    },
    {
        name: "pins documented detail stages, tabs, and no banned aliases",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const detail = subject.renderDetail(detailModel, handlers)
            const texts = collectText(detail.node)

            // Assert
            for (const label of ["Work", "CI", "Review", "Merge", "Overview", "Reviews", "Activity", "Files"]) {
                assert.ok(texts.includes(label), `missing documented label ${label}`)
            }
            for (const text of texts) {
                assert.equal(/loop session|background loop|inbox/i.test(text), false, `banned copy: ${text}`)
            }
        },
    },
    {
        name: "pins the documented interaction states and error recovery",
        run(_t, _subject) {
            // Arrange
            const tokens = modelModule.PANEL_DESIGN_TOKENS

            // Act
            const states = tokens.interaction

            // Assert
            assert.deepEqual(Object.keys(states), [
                "default",
                "hover",
                "focus",
                "active",
                "disabled",
                "loading",
                "empty",
                "error",
            ])
            assert.equal(states.error?.recovery, "Retry")
        },
    },
]

for (const control of controls) {
    cases.push({
        name: `control ${control.key} dispatches ${control.handler}`,
        run(_t, subject) {
            // Arrange
            const recorder = createRecorder()
            const event = eventFor(control.key)
            const rendered = control.detail
                ? subject.renderDetail(control.model ?? detailModel, recorder.handlers)
                : subject.render(control.model ?? boardModel, recorder.handlers)
            const node = findUiNode(rendered.node, control.key)
            const onPress = node?.props.onPress as ((...args: unknown[]) => void) | undefined

            // Act
            onPress?.(event)

            // Assert
            assert.ok(node, `missing control ${control.key}`)
            assert.equal(typeof onPress, "function")
            assert.equal(recorder.calls.length, 1)
            const call = recorder.calls[0]
            assert.equal(call?.name, control.handler)
            if (control.derivedArgs) {
                assert.deepEqual(call?.args, control.derivedArgs)
            } else if (control.derivedRule) {
                assert.deepEqual(call?.args, [
                    {
                        id: "R-0001",
                        title: "Rule one",
                        meta: "must · policy",
                        severity: "must",
                        kind: "policy",
                        enforcement: "command",
                        check: "npm test",
                        scope: ["plugin/gui"],
                        scopeLabel: "plugin/gui",
                        source: "user",
                        sourceTask: "T-0020",
                        preventionTask: "T-0021",
                        active: true,
                        archived: false,
                        text: "Always test.",
                    },
                ])
            } else if (control.derivedAttachment) {
                assert.deepEqual(call?.args, [
                    {
                        id: "att1",
                        displayName: "notes.txt",
                        mediaType: "text/plain",
                        sizeLabel: "2.0 KiB",
                        storagePath: ".fleet/attachments/notes.txt",
                        sha256: "abc123",
                        byteSize: 2048,
                    },
                ])
            } else if (control.derivedTrail) {
                assert.deepEqual(call?.args, [control.derivedTrail.id, control.derivedTrail.index])
            } else {
                assert.deepEqual(call?.args, [event])
            }
        },
    })
}

cases.push({
    name: "rendering reads the projected model without dispatching any handler",
    run(_t, subject) {
        // Arrange
        const recorder = createRecorder()

        // Act
        const rendered = subject.render(boardModel, recorder.handlers)

        // Assert
        assert.ok(findUiNode(rendered.node, "fleet-card-T-0001"))
        assert.deepEqual(recorder.calls, [])
    },
})

cases.push({
    name: "a failing handler double propagates its error through the event wrapper",
    run(_t, subject) {
        // Arrange
        const failure = new BoardUiHandlerFailureError("refresh handler failed")
        const recorder = createRecorder({
            refresh: () => {
                throw failure
            },
        })
        const rendered = subject.render(boardModel, recorder.handlers)
        const onPress = findUiNode(rendered.node, "fleet-refresh")?.props.onPress as (...args: unknown[]) => void

        // Act
        let caught: unknown
        try {
            onPress(eventFor("fleet-refresh"))
        } catch (error) {
            caught = error
        }

        // Assert
        assert.equal(caught, failure)
    },
})

cases.push(
    {
        name: "renders em dash stage placeholders when the task has no delivery",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                detail: { id: "T-0002", task: quietTask, history: [], loading: false, error: "" },
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-ci")?.text, "—")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-merge")?.text, "—")
        },
    },
    {
        name: "renders every board button at the 44x44px touch target in a mobile model",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({ placement: "mobile", touchTargets: true })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            const buttons = buttonNodes(rendered.node)
            assert.ok(buttons.length > 0)
            for (const button of buttons) {
                assert.equal(button.props.minH, 44, String(button.props.key))
                assert.equal(button.props.minW, 44, String(button.props.key))
            }
        },
    },
    {
        name: "renders every board button at the 40px desktop target in a desktop model",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const buttons = buttonNodes(rendered.node)
            assert.ok(buttons.length > 0)
            for (const button of buttons) assert.equal(button.props.minH, 40, String(button.props.key))
        },
    },
)

export function defineBoardUiContracts(): void {
    defineContractSuite("psychoscript board view adapter", implementations, cases)
    test("psychoscript board view adapter contract [host adapter @opencode/ui boundary]: rendering and pressing controls sends no RPC call", (t) => {
        // Arrange
        const subject = implementations[1].create(t)
        const recorder = createRecorder()
        const rendered = subject.render(boardModel, recorder.handlers)
        const onPress = findUiNode(rendered.node, "fleet-card-T-0001")?.props.onPress as (...args: unknown[]) => void

        // Act
        onPress(eventFor("fleet-card-T-0001"))

        // Assert
        assert.equal(recorder.calls.length, 1)
        const rpcCalls = subject.rpcCalls
        assert.equal(typeof rpcCalls, "function")
        assert.equal(rpcCalls?.(), 0)
    })
}
