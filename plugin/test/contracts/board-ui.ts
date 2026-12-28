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
        checks_state: "passing",
        checks_passing: 2,
        checks_total: 3,
        checks_pending: 0,
        checks_failing: 1,
        review_state: "approved",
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

type WidthState = BoardState & { width?: number }

function modelAtWidth(width: number, overrides: Partial<WidthState> = {}): BoardModel {
    const state: WidthState = {
        ...baseState,
        detail: closedDetail,
        rules: closedRules,
        glossary: closedGlossary,
        ...overrides,
        width,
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

const controls: readonly ControlCase[] = [
    { key: "fleet-refresh", handler: "refresh" },
    { key: "fleet-switch-view", handler: "switchView" },
    { key: "fleet-run", handler: "tick" },
    { key: "fleet-pause", handler: "pause" },
    {
        key: "fleet-pause",
        handler: "resume",
        model: boardModelFor({ status: { ...baseState.status, paused: true } }),
    },
    { key: "fleet-restart-loop", handler: "restartLoop" },
    { key: "fleet-add", handler: "add" },
    { key: "fleet-fleet-actions", handler: "fleetActions" },
    { key: "fleet-search", handler: "search" },
    {
        key: "fleet-tag-filter",
        handler: "chooseBoardTags",
        model: boardModelFor({ tagFilters: { board: ["alpha"], lanes: {} } }),
    },
    {
        key: "fleet-tag-ready",
        handler: "chooseColumnTags",
        model: boardModelFor({ tagFilters: { board: [], lanes: { ready: ["core"] } } }),
        derivedArgs: ["ready"],
    },
    { key: "fleet-sort-link", handler: "toggleSync" },
    { key: "fleet-clear-filter", handler: "clearFilter", model: boardModelFor({ filter: "worker" }) },
    { key: "fleet-sort-ready", handler: "chooseSort", derivedArgs: ["ready"] },
    { key: "fleet-sort-flip-ready", handler: "flipSort", derivedArgs: ["ready"] },
    { key: "fleet-card-T-0001", handler: "openTask", derivedArgs: ["T-0001"] },
    { key: "fleet-rules-refresh", handler: "refreshRules", model: rulesModel },
    { key: "fleet-rules-add", handler: "addRule", model: rulesModel },
    { key: "fleet-rules-review", handler: "reviewRules", model: rulesModel },
    { key: "fleet-rules-close", handler: "closeRules", model: rulesModel },
    { key: "fleet-glossary-refresh", handler: "refreshGlossary", model: glossaryModel },
    { key: "fleet-glossary-close", handler: "closeGlossary", model: glossaryModel },
    { key: "fleet-rule-update-R-0001", handler: "updateRule", model: rulesModel, derivedRule: true },
    { key: "fleet-rule-archive-R-0001", handler: "archiveRule", model: rulesModel, derivedRule: true },
    {
        key: "fleet-rule-source-task-R-0001",
        handler: "openLinkedTask",
        model: rulesModel,
        derivedArgs: ["T-0020"],
    },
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
    { key: "fleet-detail-refresh", handler: "refreshDetail", model: detailModel, detail: true },
    { key: "fleet-detail-close", handler: "closeDetail", model: detailModel, detail: true },
    { key: "fleet-attachment-add", handler: "addAttachment", model: detailModel, detail: true },
    {
        key: "fleet-attachment-open-att1",
        handler: "openAttachment",
        model: detailModel,
        detail: true,
        derivedAttachment: true,
    },
    {
        key: "fleet-attachment-remove-att1",
        handler: "removeAttachment",
        model: detailModel,
        detail: true,
        derivedAttachment: true,
    },
    {
        key: "fleet-detail-trail-0",
        handler: "jumpDetail",
        model: detailModel,
        detail: true,
        derivedTrail: { id: "T-0000", index: 0 },
    },
    {
        key: "fleet-detail-trail-1",
        handler: "jumpDetail",
        model: detailModel,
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
            assert.ok(findUiNode(rendered.node, "fleet-columns"))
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
        name: "renders header counts with the workspace directory",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-directory")?.text, "/repo")
            assert.match(String(findUiNode(rendered.node, "fleet-counts")?.text), /1 ready/)
            assert.equal(
                findUiNode(rendered.node, "fleet-version")?.text,
                "plugin 0.8.23+abc1234-dirty · engine 0.8.1 · protocol 12",
            )
        },
    },
    {
        name: "marks paused counts in danger while keeping running counts in base",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ status: { ...baseState.status, paused: true } }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-counts")?.props.color, "status-danger")
        },
    },
    {
        name: "renders a workspace fallback when the directory is empty",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(modelFor({ directory: "" }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-directory")?.text, "No workspace")
        },
    },
    {
        name: "renders loading columns without status lines and hides empty text",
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
            assert.equal(findUiNode(rendered.node, "fleet-column-loading-ready")?.text, "loading…")
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-load"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-version"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-tick-line"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-diagnostics"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-loop"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-orchestrator"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-task-actions"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-rules"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-fleet-actions")?.props.text, "Fleet actions")
            assert.equal(findUiNode(rendered.node, "fleet-run")?.props.minH, 40)
        },
    },
    {
        name: "renders empty columns",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ tasks: [] }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready")?.text, "No tasks")
            assert.equal(findUiNode(rendered.node, "fleet-column-count-ready")?.text, "0")
        },
    },
    {
        name: "renders sorted column headers with the flip control between the sort and count nodes",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const header = findUiNode(rendered.node, "fleet-column-header-ready")
            assert.deepEqual(
                header?.children?.map((child) => child.props.key),
                ["fleet-column-title-ready", "fleet-sort-ready", "fleet-sort-flip-ready", "fleet-column-count-ready"],
            )
        },
    },
    {
        name: "renders unsorted column controls without a flip control",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                boardModelFor({ sort: { sync: false, columns: {} }, loaded: true }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-sort-ready")?.props.text, "Sort")
            assert.equal(findUiNode(rendered.node, "fleet-sort-flip-ready"), undefined)
        },
    },
    {
        name: "renders task cards with flags, blocked labels, and sort controls",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-column-title-ready")?.text, "Ready")
            assert.match(String(findUiNode(rendered.node, "fleet-card-flags-T-0001")?.text), /PR #42/)
            assert.equal(findUiNode(rendered.node, "fleet-card-blocked-T-0001")?.text, "Blocked: waiting on review")
            assert.equal(findUiNode(rendered.node, "fleet-card-flags-T-0002"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-card-blocked-T-0002"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-sort-ready")?.props.text, "Last changed")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0001")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0002")?.props.color, "status-info")
            assert.equal(findUiNode(rendered.node, "fleet-card-risk-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-badge-risk-T-0001")?.props.pad, 4)
            assert.equal(findUiNode(rendered.node, "fleet-card-badge-risk-T-0001")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-badge-risk-T-0001")?.props.radius, 4)
            assert.equal(findUiNode(rendered.node, "fleet-card-badge-size-T-0001")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-badge-priority-T-0001")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-sort-flip-ready")?.props.text, "Desc ↓")
            assert.equal(findUiNode(rendered.node, "fleet-sort-controls-label")?.text, "Sort columns")
            assert.equal(findUiNode(rendered.node, "fleet-sort-link")?.props.text, "Link sorts: on")
            assert.equal(findUiNode(rendered.node, "fleet-sort-link")?.props.pressed, true)
        },
    },
    {
        name: "renders card title first and marks the card focusable",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const card = findUiNode(rendered.node, "fleet-card-T-0001")
            assert.ok(card)
            assert.equal(card.children?.[0]?.props.key, "fleet-card-title-T-0001")
            assert.equal(card.children?.[1]?.props.key, "fleet-card-top-T-0001")
            assert.equal(card.props.focusable, true)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.color, "text-weak")
        },
    },
    {
        name: "groups load, tick, and version into one weak diagnostics row",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const diagnostics = findUiNode(rendered.node, "fleet-diagnostics")
            assert.ok(diagnostics)
            assert.deepEqual(
                diagnostics.children?.map((child) => child.props.key),
                ["fleet-load", "fleet-tick-line", "fleet-version"],
            )
            for (const key of ["fleet-load", "fleet-tick-line", "fleet-version"]) {
                assert.equal(findUiNode(rendered.node, key)?.props.size, 12)
                assert.equal(findUiNode(rendered.node, key)?.props.color, "text-weak")
            }
            assert.deepEqual(
                findUiNode(rendered.node, "fleet-header")?.children?.map((child) => child.props.key),
                ["fleet-title", "fleet-directory", "fleet-counts", "fleet-loop-status"],
            )
        },
    },
    {
        name: "gives status chips semantic tones",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelFor({
                detail: {
                    id: "T-0001",
                    task: { ...richTask, status: "doing" },
                    history: [],
                    loading: false,
                    error: "",
                },
                rules: closedRules,
                glossary: closedGlossary,
            })

            // Act
            const rendered = subject.renderDetail(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail-status")?.props.color, "status-info")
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
                    [`fleet-card-id-${task.id}`],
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
                    "fleet-card-id-T-0001",
                    "fleet-card-badge-size-T-0001",
                    "fleet-card-badge-risk-T-0001",
                    "fleet-card-badge-priority-T-0001",
                ],
            )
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
        name: "renders refreshing, error, and notice status lines",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                modelFor({ loaded: true, refreshing: true, error: "connection refused", notice: "retrying" }),
                handlers,
            )

            // Assert
            assert.ok(findUiNode(rendered.node, "fleet-loading"))
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.text, "connection refused")
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-notice")?.text, "retrying")
            assert.equal(String(findUiNode(rendered.node, "fleet-load")?.text).includes("load 1/4"), true)
            assert.equal(String(findUiNode(rendered.node, "fleet-tick-line")?.text).includes("needs tick: yes"), true)
        },
    },
    {
        name: "renders the missing-board state and hides columns and loading rows",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                modelFor({
                    fleetMissing: true,
                    phase: "ready",
                    loaded: false,
                    refreshing: true,
                    tasks: [],
                    status: null,
                    detail: { ...modelModule.EMPTY_DETAIL, history: [] },
                    rules: { open: false, rules: [], loading: false, error: "" },
                }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-missing-title")?.text, "No Fleet board in this workspace")
            assert.equal(findUiNode(rendered.node, "fleet-missing-workspace")?.text, "Workspace: /repo")
            assert.equal(
                findUiNode(rendered.node, "fleet-missing-detail")?.text,
                "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.",
            )
            assert.ok(findUiNode(rendered.node, "fleet-missing-check"))
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-loading"), undefined)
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
        name: "renders populated detail metadata, sections, and trail links",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(detailModel, handlers)

            // Assert
            assert.deepEqual(
                [
                    "fleet-detail-status",
                    "fleet-detail-chip-priority",
                    "fleet-detail-chip-size",
                    "fleet-detail-chip-risk",
                ].map((key) => findUiNode(rendered.node, key)?.text),
                ["ready", "P2", "M", "risky"],
            )
            assert.equal(findUiNode(rendered.node, "fleet-detail-review-summary"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-work")?.text, "ready")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-ci")?.text, "2/3 passing")
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-stage-value-review")?.text,
                "1/2 approvals · verification required",
            )
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-value-merge")?.text, "Merged")
            const pair = (index: number) => [
                findUiNode(rendered.node, `fleet-detail-meta-label-${index}`)?.text,
                findUiNode(rendered.node, `fleet-detail-meta-value-${index}`)?.text,
            ]
            assert.deepEqual(pair(0), ["Priority", "P2"])
            assert.deepEqual(pair(4), ["Owner", "worker"])
            assert.deepEqual(pair(5), ["Lease", "2026-01-02 03:04:05"])
            assert.deepEqual(pair(10), ["Head", "—"])
            assert.equal(findUiNode(rendered.node, "fleet-detail-touch-0")?.text, "• plugin/gui")
            assert.deepEqual(pair(14), ["Remote reference", "#24"])
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-task")?.text, "Task")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-timeline")?.text, "Timeline")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-code")?.text, "Code")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-tracking")?.text, "Tracking")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-99"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-label-3")?.text, "Parent")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-link-3")?.props.text, "T-0000")
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-link-dependencies-0")?.props.text,
                "T-0000 · T-0000 (unknown)",
            )
            assert.equal(
                findUiNode(rendered.node, "fleet-detail-link-children-0")?.props.text,
                "T-0003 · Child task (ready)",
            )
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.text, "Remote sync")
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-sync-0")?.text, "#24")
            assert.equal(findUiNode(rendered.node, "fleet-attachment-name-att1")?.text, "notes.txt")
            assert.equal(findUiNode(rendered.node, "fleet-attachment-meta-att1")?.text, "text/plain · 2.0 KiB")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-attachments")?.text, "Attachments")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-acceptance")?.text, "Acceptance criteria")
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-acceptance-0")?.text, "Line one")
            assert.equal(findUiNode(rendered.node, "fleet-detail-line-acceptance-1")?.text, "Line two")
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail-0")?.props.text, "T-0000 · T-0000")
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail-1")?.props.text, "T-0001 · Ready task")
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
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.radius, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-body")?.props.gap, 16)
            assert.equal(findUiNode(rendered.node, "fleet-detail-chip-box-status")?.props.pad, 4)
            assert.equal(findUiNode(rendered.node, "fleet-detail-chip-box-status")?.props.radius, 4)
            assert.equal(findUiNode(rendered.node, "fleet-detail-chip-box-status")?.props.border, "border-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-block-task")?.props.gap, 4)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-block-sync")?.props.gap, 4)
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-task")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-meta-group-task")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.size, 14)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.lineHeight, 20)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.weight, 600)
            assert.ok(findUiNode(rendered.node, "fleet-detail-stages"))
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-work")?.text, "Work")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-ci")?.text, "CI")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-review")?.text, "Review")
            assert.equal(findUiNode(rendered.node, "fleet-detail-stage-merge")?.text, "Merge")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-overview")?.text, "Overview")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-overview")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-overview")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-reviews")?.text, "Reviews")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-reviews")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-reviews")?.props.weight, 400)
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-activity")?.text, "Activity")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-activity")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-files")?.text, "Files")
            assert.equal(findUiNode(rendered.node, "fleet-detail-tab-files")?.props.color, "text-weak")
        },
    },
    {
        name: "lays out every column side-by-side in a horizontally scrollable row at the reported side-panel width",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelAtWidth(623)

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.deepEqual(model.layout, { columnWidth: 289, gap: 12, width: 623, visibleColumns: 2 })
            assert.equal(rendered.node.props.minW, 0)
            assert.equal(rendered.node.props.shrink, true)
            assert.equal(rendered.node.props.clip, true)
            assert.equal(findUiNode(rendered.node, "fleet-header")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-header")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-actions")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-actions")?.props.minW, 0)
            const columns = findUiNode(rendered.node, "fleet-columns")
            assert.equal(columns?.props.wrap, undefined)
            assert.equal(columns?.props.minW, 0)
            assert.equal(columns?.props.minH, 192)
            assert.equal(columns?.props.shrink, true)
            assert.equal(columns?.props.clip, true)
            assert.equal(columns?.props.scrollX, true)
            assert.equal(columns?.props.gap, 12)
            for (const column of modelModule.BOARD_COLUMNS) {
                const node = findUiNode(rendered.node, `fleet-column-${column.id}`)
                assert.equal(node?.props.w, 289)
                assert.equal(node?.props.minW, 289)
                assert.equal(node?.props.shrink, false)
                assert.equal(node?.props.clip, true)
                assert.equal(node?.props.pad, undefined)
                assert.equal(node?.props.border, undefined)
                assert.equal(node?.props.radius, undefined)
                const header = findUiNode(rendered.node, `fleet-column-header-${column.id}`)
                assert.equal(header?.props.wrap, false)
                assert.equal(header?.props.minW, 0)
                assert.equal(header?.props.gap, 4)
            }
            const card = findUiNode(rendered.node, "fleet-card-T-0001")
            assert.equal(card?.props.w, "full")
            assert.equal(card?.props.minW, 0)
            assert.equal(card?.props.shrink, true)
            assert.equal(card?.props.gap, 4)
            assert.equal(card?.props.pad, 12)
            assert.equal(card?.props.border, "border-weak")
            assert.equal(card?.props.radius, 8)
            assert.equal(findUiNode(rendered.node, "fleet-column-cards-ready")?.props.gap, 4)
            assert.equal(findUiNode(rendered.node, "fleet-column-cards-ready")?.props.pad, 4)
            assert.equal(findUiNode(rendered.node, "fleet-column-ready")?.props.gap, 4)
            assert.equal(card?.props.focusable, true)
            assert.deepEqual(card?.children?.map((child) => child.props.key).slice(0, 2), [
                "fleet-card-title-T-0001",
                "fleet-card-top-T-0001",
            ])
            assert.equal(findUiNode(rendered.node, "fleet-card-top-T-0001")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-card-top-T-0001")?.props.minW, 0)
            const title = findUiNode(rendered.node, "fleet-card-title-T-0001")
            assert.equal(title?.props.w, "full")
            assert.equal(title?.props.wrap, true)
            assert.equal(title?.props.shrink, true)
            assert.equal(title?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-scroll-cue")?.text, "Scroll sideways for more columns")
            assert.equal(findUiNode(columns, "fleet-scroll-cue"), undefined)
        },
    },
    {
        name: "keeps fixed-width horizontally scrollable columns on a narrow side panel",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelAtWidth(360)

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(model.compact, true)
            assert.deepEqual(model.layout, { columnWidth: 336, gap: 12, width: 360, visibleColumns: 1 })
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.scrollX, true)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.wrap, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.w, 336)
            assert.equal(findUiNode(rendered.node, "fleet-column-doing")?.props.w, 336)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.minW, 336)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.shrink, false)
            assert.equal(rendered.node.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-scroll-cue")?.text, "Scroll sideways for more columns")
        },
    },
    {
        name: "keeps compact padding and fixed columns just below the compact threshold",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelAtWidth(487)

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(model.compact, true)
            assert.deepEqual(model.layout, { columnWidth: 463, gap: 12, width: 487, visibleColumns: 1 })
            assert.equal(rendered.node.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-column-ready")?.props.w, 463)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.scrollX, true)
        },
    },
    {
        name: "keeps every column fixed-width and horizontally scrollable on a mobile placement",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = modelAtWidth(623, { placement: "mobile" })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.deepEqual(model.layout, { columnWidth: 293, gap: 12, width: 623, visibleColumns: 2 })
            assert.equal(rendered.node.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.scrollX, true)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.wrap, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.w, 293)
            assert.equal(findUiNode(rendered.node, "fleet-column-cancelled")?.props.w, 293)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.minW, 293)
            assert.equal(findUiNode(rendered.node, "fleet-column-cancelled")?.props.shrink, false)
        },
    },
    {
        name: "uses one full-width column and a visible sideways cue when no panel width is available for side panels",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.deepEqual(boardModel.layout, { columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.scrollX, true)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.wrap, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.gap, 12)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-column-cancelled")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.shrink, false)
            assert.equal(findUiNode(rendered.node, "fleet-card-T-0001")?.props.focusable, true)
            const columns = findUiNode(rendered.node, "fleet-columns")
            assert.equal(findUiNode(rendered.node, "fleet-scroll-cue")?.text, "Scroll sideways for more columns")
            assert.equal(findUiNode(columns, "fleet-scroll-cue"), undefined)
        },
    },
    {
        name: "uses one full-width column and a visible sideways cue in the popup dialog",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ placement: "popup" }), handlers)

            // Assert
            assert.equal(rendered.node.props.pad, 12)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.scrollX, true)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.wrap, undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns")?.props.gap, 12)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-column-cancelled")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-column-backlog")?.props.shrink, false)
            const columns = findUiNode(rendered.node, "fleet-columns")
            assert.equal(findUiNode(rendered.node, "fleet-scroll-cue")?.text, "Scroll sideways for more columns")
            assert.equal(findUiNode(columns, "fleet-scroll-cue"), undefined)
        },
    },
    {
        name: "keeps board columns in place while task detail is absent from the board region",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const boardRendered = subject.render(detailModel, handlers)

            // Assert
            assert.ok(findUiNode(boardRendered.node, "fleet-columns"))
            assert.ok(findUiNode(boardRendered.node, "fleet-card-T-0001"))
            assert.equal(findUiNode(boardRendered.node, "fleet-detail"), undefined)
        },
    },
    {
        name: "renders task detail in its own overlay without board columns or rules",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const detailRendered = subject.renderDetail(detailModel, handlers)

            // Assert
            assert.ok(findUiNode(detailRendered.node, "fleet-detail"))
            assert.equal(findUiNode(detailRendered.node, "fleet-columns"), undefined)
            assert.equal(findUiNode(detailRendered.node, "fleet-rules-panel"), undefined)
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
            assert.ok(findUiNode(rendered.node, "fleet-actions"))
            assert.equal(findUiNode(rendered.node, "fleet-rules-panel"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-columns"), undefined)
        },
    },
    {
        name: "wraps status and rules content inside their containers",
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
            const rendered = subject.render(
                modelFor({
                    detail: closedDetail,
                    rules: { open: true, rules: baseState.rules.rules, loading: false, error: "" },
                    loaded: true,
                    refreshing: true,
                    error: "connection refused",
                    notice: "retrying",
                }),
                handlers,
            )

            // Assert
            assert.equal(model.rules?.rules.length, 3)
            const errorRow = findUiNode(rendered.node, "fleet-error")
            assert.equal(errorRow?.props.w, "full")
            assert.equal(errorRow?.props.wrap, true)
            assert.equal(errorRow?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-loading")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-loading")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-diagnostics")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-diagnostics")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-diagnostics")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-load")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-load")?.props.shrink, true)
            assert.equal(findUiNode(rendered.node, "fleet-load")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-tick-line")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-notice")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-notice")?.props.wrap, true)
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
        name: "renders checkpoint entries, description lines, and touches as separate items",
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
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-acceptance"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-dependencies"), undefined)
        },
    },
    {
        name: "wraps detail content inside its container",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.renderDetail(detailModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-detail")?.props.shrink, true)
            const header = findUiNode(rendered.node, "fleet-detail-header")
            assert.equal(header?.props.wrap, undefined)
            assert.equal(header?.props.minW, 0)
            assert.deepEqual(
                uiNodes(header)
                    .filter((node) => node !== header)
                    .map((node) => node.props.key),
                ["fleet-detail-title", "fleet-detail-back", "fleet-detail-refresh", "fleet-detail-close"],
            )
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-detail-title")?.props.grow, 1)
            for (const action of ["back", "refresh", "close"]) {
                assert.equal(findUiNode(rendered.node, `fleet-detail-${action}`)?.props.shrink, false)
            }
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.w, "full")
            assert.equal(findUiNode(rendered.node, "fleet-detail-section-sync")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-att1")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-att1")?.props.minW, 0)
            assert.equal(findUiNode(rendered.node, "fleet-attachment-path-att1")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail")?.props.wrap, true)
            assert.equal(findUiNode(rendered.node, "fleet-detail-trail")?.props.minW, 0)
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
        name: "renders an error state without a loading row and keeps Retry working",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(
                boardModelFor({
                    loaded: false,
                    phase: "error",
                    error: "connection refused",
                    status: null,
                    tasks: [],
                }),
                handlers,
            )

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-loading"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-error-text")?.text, "connection refused")
            assert.ok(findUiNode(rendered.node, "fleet-retry"))
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready")?.text, "Unavailable")
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready")?.props.color, "status-danger")
            assert.equal(findUiNode(rendered.node, "fleet-column-count-ready")?.text, "—")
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
            assert.equal(findUiNode(rendered.node, "fleet-filter-query")?.text, "Filter: worker")
            assert.equal(findUiNode(rendered.node, "fleet-filter-count")?.text, "1 match")
            assert.ok(findUiNode(rendered.node, "fleet-clear-filter"))
            assert.equal(findUiNode(rendered.node, "fleet-search")?.props.text, "Change filter…")
        },
    },
    {
        name: "marks filtered-empty columns with a no-match label",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ filter: "missing" }), handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-filter-count")?.text, "0 matches")
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready")?.text, "No matches")
            assert.equal(findUiNode(rendered.node, "fleet-column-count-ready")?.text, "0")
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
        name: "improves board metadata hierarchy and readability",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.size, 20)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-title")?.props.lineHeight, 24)
            assert.equal(findUiNode(rendered.node, "fleet-directory")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-directory")?.props.lineHeight, 18)
            assert.equal(findUiNode(rendered.node, "fleet-counts")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-counts")?.props.lineHeight, 18)
            assert.equal(findUiNode(rendered.node, "fleet-counts")?.props.color, "text-base")
            assert.equal(findUiNode(rendered.node, "fleet-loop-status")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-column-title-ready")?.props.size, 16)
            assert.equal(findUiNode(rendered.node, "fleet-column-title-ready")?.props.lineHeight, 24)
            assert.equal(findUiNode(rendered.node, "fleet-column-title-ready")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-column-count-ready")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.lineHeight, 18)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-card-id-T-0001")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.size, 14)
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.lineHeight, 20)
            assert.equal(findUiNode(rendered.node, "fleet-card-title-T-0001")?.props.weight, 600)
            assert.equal(findUiNode(rendered.node, "fleet-card-flags-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-blocked-T-0001")?.props.size, 12)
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
                    "fleet-lane-backlog",
                    "fleet-lane-ready",
                    "fleet-lane-doing",
                    "fleet-lane-review",
                    "fleet-lane-blocked",
                    "fleet-lane-done",
                    "fleet-lane-cancelled",
                    "fleet-lane-archived",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-lane-archived")?.text, "Archived")
            assert.ok(findUiNode(rendered.node, "fleet-footer"))
            assert.equal(findUiNode(rendered.node, "fleet-footer-sync")?.text, "Link sorts: on")
        },
    },
    {
        name: "keeps a compact toolbar with one primary action and Fleet actions as the menu",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const actions = findUiNode(rendered.node, "fleet-actions")
            const buttons = actions ? buttonNodes(actions) : []
            assert.deepEqual(
                buttons.map((button) => button.props.key),
                [
                    "fleet-refresh",
                    "fleet-switch-view",
                    "fleet-run",
                    "fleet-pause",
                    "fleet-restart-loop",
                    "fleet-add",
                    "fleet-fleet-actions",
                    "fleet-search",
                ],
            )
            assert.equal(buttons.filter((button) => button.props.variant === "contrast").length, 1)
            assert.equal(findUiNode(rendered.node, "fleet-run")?.props.variant, "contrast")
            assert.equal(findUiNode(rendered.node, "fleet-refresh")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-switch-view")?.props.variant, "ghost")
            assert.equal(findUiNode(rendered.node, "fleet-pause")?.props.variant, "neutral")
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
        name: "renders tag controls and one chip line only on tagged cards",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()
            const model = boardModelFor({
                tasks: [{ ...richTask, tags: ["core", "ui"] }, quietTask],
            })

            // Act
            const rendered = subject.render(model, handlers)

            // Assert
            assert.equal(findUiNode(rendered.node, "fleet-tag-filter")?.props.text, "Tags")
            assert.equal(findUiNode(rendered.node, "fleet-tag-ready")?.props.text, "#")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.text, "#core #ui")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.wrap, false)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.size, 12)
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0001")?.props.color, "text-weak")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0002"), undefined)
        },
    },
    {
        name: "shows active tag filters even when tasks carry no tags",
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
            assert.equal(findUiNode(rendered.node, "fleet-tag-filter")?.props.text, "Tags: #alpha #beta")
            assert.equal(findUiNode(rendered.node, "fleet-tag-ready")?.props.text, "#1")
            assert.equal(findUiNode(rendered.node, "fleet-tag-backlog")?.props.text, "#")
            assert.equal(findUiNode(rendered.node, "fleet-card-tags-T-0002"), undefined)
        },
    },
    {
        name: "shows an empty filtered column when column tags exclude its tasks",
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
            assert.equal(findUiNode(rendered.node, "fleet-column-count-ready")?.text, "0")
            assert.equal(findUiNode(rendered.node, "fleet-empty-ready")?.text, "No matches")
            assert.equal(findUiNode(rendered.node, "fleet-card-T-0003"), undefined)
        },
    },
    {
        name: "keeps loop and orchestrator actions out of the toolbar for a loop parent outside the current session",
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
            const actions = findUiNode(rendered.node, "fleet-actions")
            const buttons = actions ? buttonNodes(actions) : []
            assert.deepEqual(
                buttons.map((button) => button.props.key),
                [
                    "fleet-refresh",
                    "fleet-switch-view",
                    "fleet-run",
                    "fleet-pause",
                    "fleet-restart-loop",
                    "fleet-add",
                    "fleet-fleet-actions",
                    "fleet-search",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-open-loop"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-orchestrator"), undefined)
        },
    },
    {
        name: "keeps loop and orchestrator actions out of the toolbar inside the Fleet loop",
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
            const actions = findUiNode(rendered.node, "fleet-actions")
            const buttons = actions ? buttonNodes(actions) : []
            assert.deepEqual(
                buttons.map((button) => button.props.key),
                [
                    "fleet-refresh",
                    "fleet-switch-view",
                    "fleet-run",
                    "fleet-pause",
                    "fleet-restart-loop",
                    "fleet-add",
                    "fleet-fleet-actions",
                    "fleet-search",
                ],
            )
            assert.equal(findUiNode(rendered.node, "fleet-open-loop"), undefined)
            assert.equal(findUiNode(rendered.node, "fleet-open-orchestrator"), undefined)
        },
    },
    {
        name: "renders an enabled Restart loop control in the board toolbar",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModel, handlers)

            // Assert
            const restart = findUiNode(rendered.node, "fleet-restart-loop")
            assert.equal(restart?.type, "button")
            assert.equal(restart?.props.text, "Restart loop")
            assert.equal(restart?.props.variant, "neutral")
            assert.equal(restart?.props.disabled, false)
            assert.equal(restart?.props.loading, false)
        },
    },
    {
        name: "disables the Restart loop control when the board cannot act",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ busy: true }), handlers)

            // Assert
            const restart = findUiNode(rendered.node, "fleet-restart-loop")
            assert.equal(restart?.props.disabled, true)
            assert.equal(restart?.props.loading, false)
        },
    },
    {
        name: "shows the Restart loop control disabled and loading while a restart is in flight",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const rendered = subject.render(boardModelFor({ restarting: true }), handlers)

            // Assert
            const restart = findUiNode(rendered.node, "fleet-restart-loop")
            assert.equal(restart?.props.disabled, true)
            assert.equal(restart?.props.loading, true)
        },
    },
    {
        name: "pins documented lanes, detail stages, tabs, canonical Fleet loop copy, and no banned aliases",
        run(_t, subject) {
            // Arrange
            const { handlers } = createRecorder()

            // Act
            const board = subject.render(
                modelFor({ detail: closedDetail, rules: closedRules, glossary: closedGlossary }),
                handlers,
            )
            const detail = subject.renderDetail(detailModel, handlers)
            const texts = [...collectText(board.node), ...collectText(detail.node)]

            // Assert
            assert.ok(texts.some((text) => text.startsWith("In progress ·")))
            for (const label of [
                "Archived",
                "Work",
                "CI",
                "Review",
                "Merge",
                "Overview",
                "Reviews",
                "Activity",
                "Files",
                "Fleet actions",
            ]) {
                assert.ok(texts.includes(label), `missing documented label ${label}`)
            }
            for (const text of texts) {
                assert.equal(/loop session|background loop|inbox/i.test(text), false, `banned copy: ${text}`)
            }
            const states = modelModule.PANEL_DESIGN_TOKENS.interaction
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
            assert.ok(node, `missing control ${control.key}`)
            const onPress = node.props.onPress
            assert.equal(typeof onPress, "function")

            // Act
            ;(onPress as (...args: unknown[]) => void)(event)

            // Assert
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
