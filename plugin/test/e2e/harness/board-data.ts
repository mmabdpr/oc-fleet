import type { LoopRestartReply } from "../../../src/loop-restart.ts"
import type { EnsureResult, PauseResult, TickResult } from "../../../src/tui-controller.ts"
import type { AttachmentMetadata, AttachmentTask } from "../../../src/ui-model.ts"
import type {
    BoardStatus,
    BoardTask,
    LoopInfo,
    LoopState,
    ProjectRule,
    QuotaPlan,
    Stats,
    SyncStatus,
} from "../../../src/tui-types.ts"

export type BoardFixtureState = "populated" | "empty" | "blocked" | "tokens" | "tagged" | "tag-overflow"

export type BoardDataPortOptions = {
    state?: BoardFixtureState
    loop?: Partial<LoopInfo>
    long?: boolean
    failModelRecover?: boolean
    failLoopRestart?: boolean
    unreadableOverride?: boolean
}

export type WorkflowBoardPortOptions = {
    failModelRecover?: boolean
    failLoopRestart?: boolean
    unreadableOverride?: boolean
}

export type BoardDataPort = {
    call(method: string, params?: Record<string, unknown>): unknown
    ensure(): EnsureResult
    loop(): LoopInfo
    tick(): TickResult
    pause(): PauseResult
    resume(): Record<string, never>
    restartLoop(input?: Record<string, unknown>): LoopRestartReply
}

export type BoardFetch = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>

function makeTask(overrides: Partial<BoardTask> & Pick<BoardTask, "id" | "title" | "status">): BoardTask {
    return {
        touches: ["plugin/src/tui.tsx"],
        size: "S",
        risk: "standard",
        priority: 10,
        review_count: 0,
        verify_required: false,
        attempts: 0,
        block_count: 0,
        iteration: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
        deps: [],
        dependents: [],
        deps_done: true,
        approvals: 0,
        approving_families: [],
        review_total: 0,
        verified: false,
        lease_expired: false,
        can_finish: false,
        tags: [],
        ...overrides,
    }
}

const tasks: BoardTask[] = [
    makeTask({
        id: "T-0101",
        title: "Backlog alpha",
        status: "backlog",
        priority: 10,
        updated_at: "2026-01-01T00:00:00Z",
    }),
    makeTask({
        id: "T-0102",
        title: "Backlog beta",
        status: "backlog",
        priority: 30,
        updated_at: "2026-01-03T00:00:00Z",
    }),
    makeTask({
        id: "T-0103",
        title: "Backlog gamma with an intentionally long descriptive title",
        status: "backlog",
        priority: 20,
        updated_at: "2026-01-02T00:00:00Z",
        owner: "coordinator-with-a-long-name",
        deps: ["T-0101", "T-0102"],
        sync_reference: "#42-with-a-very-long-sync-reference",
    }),
    makeTask({
        id: "T-0201",
        title: "Ready alpha",
        status: "ready",
        priority: 10,
        updated_at: "2026-01-01T00:00:00Z",
    }),
    makeTask({
        id: "T-0202",
        title: "Ready beta",
        status: "ready",
        priority: 30,
        updated_at: "2026-01-03T00:00:00Z",
    }),
    makeTask({
        id: "T-0203",
        title: "Ready gamma",
        status: "ready",
        priority: 20,
        updated_at: "2026-01-02T00:00:00Z",
    }),
]

const status: BoardStatus = {
    root: "/repo",
    counts: { backlog: 3, ready: 3, doing: 0, review: 0, blocked: 0, done: 0, cancelled: 0, archived: 0 },
    wip: { doing: 0, max: 3, review: 0, load: 0, max_load: 4, mode: "auto" },
    needs_tick: false,
    reasons: [],
    in_flight: [],
    reviews_pending: [],
    delivery_pending: [],
    ready: [],
    blocked: [],
    done_unintegrated: [],
    expired_leases: [],
    generated_at: "2026-01-04T00:00:00Z",
    plugin_version: "0.8.23",
    engine_version: "1.0.0",
    engine_protocol: 4,
}

const loopInfo: LoopInfo = { paused: false, ticks: 0 }
const loopState: LoopState = {
    ticks: 0,
    consecutive_failures: 0,
    context_limit: 100000,
    no_progress_backoff_seconds: 30,
    paused: false,
}
const stats: Stats = {
    total: tasks.length,
    counts: { backlog: 3, ready: 3 },
    throughput_7d: 0,
    review_block_rate: 0,
    blocked_reasons: {},
    active_assumptions: 0,
    by_risk: {},
}
const quota: QuotaPlan = {
    generated_at: "2026-01-04T00:00:00Z",
    smart: [],
    healthy: [],
    degraded: false,
    probe_ok: true,
    cached: false,
}
const sync: SyncStatus = {
    config_exists: false,
    config: {
        schema: 1,
        enabled: false,
        provider: "github",
        mode: "pull",
        board: {},
        mapping: {},
        import_new: false,
        export_new: false,
        close_remote_on_done: false,
        conflict_policy: "skip",
    },
    state: { schema: 1, conflicts: 0 },
    link_count: 0,
    by_status: {},
}
const rulesResponse: { count: number; rules: ProjectRule[]; markdown: string } = {
    count: 1,
    rules: [
        {
            id: "R-0001",
            title: "Workflow fixture rule",
            text: "End-to-end workflows keep their fixture state isolated.",
            kind: "requirement",
            severity: "must",
            enforcement: "review",
            check: "npm run test:e2e",
            scope: ["plugin/test/e2e"],
            source: "user",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
            active: true,
        },
    ],
    markdown: "## Project rules\n\n- **R-0001** Workflow fixture rule (must)",
}

export type GlossaryFixtureTerm = {
    term: string
    definition: string
    aliases?: string[]
    status?: string
}

export const glossaryResponse: { terms: GlossaryFixtureTerm[] } = {
    terms: [
        {
            term: "workspace",
            definition: "The shared project folder and its configuration used by every session in this repository.",
            aliases: ["project folder", "shared root directory"],
        },
        { term: "agent", definition: "Prompt file that implements a role.", aliases: ["assistant"] },
        { term: "board", definition: "Local task store shared by the workspace.", aliases: ["task board"] },
        {
            term: "change request",
            definition: "Provider-neutral request to merge changes.",
            aliases: ["merge request"],
        },
        {
            term: "legacy term",
            definition: "Retired term kept for history.",
            aliases: ["old label"],
            status: "archived",
        },
    ],
}

const MODEL_SELECTION_CATALOG = ["p/a-model", "p/b-model", "p/c-model"]
const MODEL_EFFORT_LEVELS = ["low", "medium", "high"]
const MODEL_EFFORT_ROLES = ["primary", "secondary", "fallback", "architect"]

export type ModelSelectionConflict = { role?: string; model?: string; source_path?: string; error?: string }

export type ModelSelectionRole = {
    role: string
    model: string | null
    effort: string | null
    source: string
    conflicts: ModelSelectionConflict[]
}

export type ModelSelectionView = {
    roles: ModelSelectionRole[]
    conflicts: ModelSelectionConflict[]
    effort_levels: string[]
    needs_recovery: boolean
    recovery_hint: string | null
}

type ModelSelectionState = ModelSelectionView

const initialConflict: ModelSelectionConflict = {
    role: "architect",
    model: "p/x-model",
    source_path: "global/opencode.jsonc",
}

const unreadableConflict: ModelSelectionConflict = {
    source_path: "global/opencode-unreadable.jsonc",
    error: "permission denied",
}

function initialModelSelections(options: BoardDataPortOptions = {}): ModelSelectionState {
    const conflicts: ModelSelectionConflict[] = [
        { ...initialConflict },
        ...(options.unreadableOverride === true ? [{ ...unreadableConflict }] : []),
    ]
    return {
        roles: [
            { role: "fleet", model: "p/a-model", effort: null, source: "fleet config", conflicts: [] },
            { role: "fleet-loop", model: "p/a-model", effort: null, source: "fleet config", conflicts: [] },
            {
                role: "architect",
                model: "p/b-model",
                effort: "high",
                source: "fleet config",
                conflicts: [{ ...initialConflict }],
            },
            { role: "worker", model: "p/a-model", effort: null, source: "fleet config", conflicts: [] },
            { role: "reviewer", model: "p/b-model", effort: null, source: "fleet config", conflicts: [] },
            { role: "verifier", model: "p/c-model", effort: null, source: "fleet config", conflicts: [] },
            { role: "scout", model: "p/a-model", effort: null, source: "fleet config", conflicts: [] },
            { role: "primary", model: "p/b-model", effort: "medium", source: "fleet config", conflicts: [] },
            { role: "secondary", model: "p/b-model", effort: "low", source: "fleet config", conflicts: [] },
            { role: "fallback", model: "p/c-model", effort: "low", source: "fleet config", conflicts: [] },
        ],
        conflicts,
        effort_levels: [...MODEL_EFFORT_LEVELS],
        needs_recovery: true,
        recovery_hint:
            "the live Fleet loop uses p/old-model but fleet-loop resolves to p/a-model; recover the Fleet loop to retarget it",
    }
}

function modelSelectionsView(state: ModelSelectionState): ModelSelectionView {
    return {
        roles: state.roles.map((item) => ({
            ...item,
            conflicts: item.conflicts.map((conflict) => ({ ...conflict })),
        })),
        conflicts: state.conflicts.map((conflict) => ({ ...conflict })),
        effort_levels: [...state.effort_levels],
        needs_recovery: state.needs_recovery,
        recovery_hint: state.recovery_hint,
    }
}

function modelSelectionRecord(value: unknown, label: string): Record<string, unknown> {
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
        throw new Error(`${label} must be an object`)
    }
    return value as Record<string, unknown>
}

function modelReferenceProblem(value: unknown): string | null {
    if (typeof value !== "string") return "model must be a provider/model reference"
    if (value.length === 0 || /\s/.test(value)) return "model must not be empty or contain whitespace"
    const hash = value.indexOf("#")
    if (hash >= 0 && hash === value.length - 1) return "model has an empty variant; use provider/model#variant"
    const spec = value.split("#")[0]
    const slash = spec.indexOf("/")
    return slash <= 0 || slash === spec.length - 1 ? "model must be a provider/model reference" : null
}

function withoutVariant(model: string): string {
    const hash = model.indexOf("#")
    return hash < 0 ? model : model.slice(0, hash)
}

function setModelSelections(state: ModelSelectionState, params?: Record<string, unknown>): ModelSelectionView {
    const models = params?.models
    const efforts = params?.efforts
    const modelEntries = models === undefined ? {} : modelSelectionRecord(models, "models")
    const effortEntries = efforts === undefined ? {} : modelSelectionRecord(efforts, "efforts")
    const problems: Array<{ role: string; reason: string }> = []
    if (Object.keys(modelEntries).length === 0 && Object.keys(effortEntries).length === 0) {
        problems.push({ role: "request", reason: "names no model or effort to change" })
    }
    const pendingModels: Array<{ index: number; model: string }> = []
    const pendingEfforts: Array<{ index: number; effort: string }> = []
    const known = MODEL_SELECTION_CATALOG.map(withoutVariant)
    for (const [role, model] of Object.entries(modelEntries)) {
        const index = state.roles.findIndex((item) => item.role === role)
        if (index < 0) {
            problems.push({ role, reason: "is not a selectable role" })
            continue
        }
        const malformed = modelReferenceProblem(model)
        if (malformed) {
            problems.push({ role, reason: malformed })
            continue
        }
        const modelValue = String(model)
        if (!known.includes(withoutVariant(modelValue))) {
            problems.push({ role, reason: `model ${modelValue} is not in the model catalog` })
            continue
        }
        pendingModels.push({ index, model: modelValue })
    }
    for (const [role, effort] of Object.entries(effortEntries)) {
        const index = state.roles.findIndex((item) => item.role === role)
        if (!MODEL_EFFORT_ROLES.includes(role)) {
            problems.push({ role, reason: "does not support an effort selection" })
            continue
        }
        const level = String(effort)
        if (typeof effort !== "string" || !MODEL_EFFORT_LEVELS.includes(level)) {
            problems.push({ role, reason: `effort ${level} is not one of ${MODEL_EFFORT_LEVELS.join(", ")}` })
            continue
        }
        pendingEfforts.push({ index, effort: level })
    }
    if (problems.length > 0) {
        throw new Error(
            `invalid model selection: ${problems.map((problem) => `${problem.role} ${problem.reason}`).join("; ")}`,
        )
    }
    for (const update of pendingModels) state.roles[update.index].model = update.model
    for (const update of pendingEfforts) state.roles[update.index].effort = update.effort
    return modelSelectionsView(state)
}

function recoverModelSelections(state: ModelSelectionState, options: BoardDataPortOptions): unknown {
    if (options.failModelRecover) {
        return {
            ok: false,
            action: "busy",
            error: "a Fleet loop operation is already in progress for this project",
            next_step:
                "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_model_recover.",
        }
    }
    state.needs_recovery = false
    state.recovery_hint = null
    return {
        ok: true,
        action: "retargeted",
        next_step: "The live loop session now uses the configured model.",
    }
}

function restartLoop(options: BoardDataPortOptions): unknown {
    if (options.failLoopRestart) {
        return {
            ok: false,
            action: "busy",
            error: "a Fleet loop operation is already in progress for this project",
            next_step:
                "Another Fleet loop operation is already using this project; run fleet_models to check the result or retry fleet_loop_restart.",
        }
    }
    return {
        ok: true,
        action: "restarted",
        session: "ses_loop",
        next_step: "Run fleet_tick if you want a fresh loop to start ticking.",
    }
}

const blockedTask: BoardTask = makeTask({
    id: "T-0301",
    title: "Blocked by missing approval",
    status: "blocked",
    priority: 40,
    size: "M",
    risk: "risky",
    blocked_reason: "Waiting on review approval",
    updated_at: "2026-01-04T00:00:00Z",
})

const tokenTasks: BoardTask[] = [
    makeTask({
        id: "T-0401",
        title: "Token trivial xs",
        status: "backlog",
        priority: 5,
        size: "XS",
        risk: "trivial",
        updated_at: "2026-01-01T00:00:00Z",
    }),
    makeTask({
        id: "T-0402",
        title: "Token standard s",
        status: "backlog",
        priority: 10,
        size: "S",
        risk: "standard",
        updated_at: "2026-01-02T00:00:00Z",
    }),
    makeTask({
        id: "T-0403",
        title: "Token risky m",
        status: "backlog",
        priority: 40,
        size: "M",
        risk: "risky",
        updated_at: "2026-01-03T00:00:00Z",
    }),
    makeTask({
        id: "T-0404",
        title: "Token unclassified l",
        status: "backlog",
        priority: 100,
        size: "L",
        risk: "unclassified",
        updated_at: "2026-01-04T00:00:00Z",
    }),
]

type BoardFixtureData = {
    tasks: BoardTask[]
    status: BoardStatus
    stats: Stats
}

const populatedData: BoardFixtureData = { tasks, status, stats }
const emptyStatus: BoardStatus = {
    ...status,
    counts: { backlog: 0, ready: 0, doing: 0, review: 0, blocked: 0, done: 0, cancelled: 0, archived: 0 },
    ready: [],
    blocked: [],
}
const emptyData: BoardFixtureData = {
    tasks: [],
    status: emptyStatus,
    stats: { ...stats, total: 0, counts: {}, blocked_reasons: {} },
}
const blockedData: BoardFixtureData = {
    tasks: [...tasks, blockedTask],
    status: {
        ...status,
        counts: { ...status.counts, blocked: 1 },
        blocked: [blockedTask],
    },
    stats: {
        ...stats,
        total: tasks.length + 1,
        counts: { ...stats.counts, blocked: 1 },
        blocked_reasons: { "Waiting on review approval": 1 },
    },
}

const tokenData: BoardFixtureData = {
    tasks: tokenTasks,
    status: {
        ...status,
        counts: { ...status.counts, backlog: tokenTasks.length, ready: 0 },
        ready: [],
        blocked: [],
    },
    stats: {
        ...stats,
        total: tokenTasks.length,
        counts: { backlog: tokenTasks.length },
        by_risk: { standard: 1, risky: 1, trivial: 1, unclassified: 1 },
    },
}

const taggedNames: Record<string, string[]> = {
    "T-0101": ["gui", "harness"],
    "T-0102": ["gui"],
    "T-0103": ["a-very-long-tag-name-that-must-not-overflow", "gui", "harness"],
}

/** The populated board with deterministic tags on some backlog tasks, for tag chip and filter layout checks. */
const taggedData: BoardFixtureData = {
    ...populatedData,
    tasks: tasks.map((task) => (task.id in taggedNames ? { ...task, tags: taggedNames[task.id] } : task)),
}

// Terminal chip overflow needs more short tags than one card can show: several
// short tags share a card, one card overflows into a +N summary, and T-0202
// stays untagged.
const overflowTags: Record<string, string[]> = {
    "T-0101": ["ui", "core"],
    "T-0102": ["ui"],
    "T-0103": ["ui", "core", "docs", "release", "accessibility", "performance", "terminal"],
    "T-0201": ["core"],
    "T-0203": ["docs", "ui"],
}
const tagOverflowData: BoardFixtureData = {
    ...populatedData,
    tasks: tasks.map((task) => (task.id in overflowTags ? { ...task, tags: overflowTags[task.id] } : task)),
}

const longDoneTasks: BoardTask[] = Array.from({ length: 18 }, (_, index) =>
    makeTask({
        id: `T-05${String(index + 1).padStart(2, "0")}`,
        title: `Completed task ${index + 1} with a deliberately long descriptive title for wrapped toolbar checks`,
        status: "done",
        priority: 10 + index,
        updated_at: "2026-01-03T00:00:00Z",
    }),
)
const longData: BoardFixtureData = {
    tasks: [...tasks, ...longDoneTasks],
    status: {
        ...status,
        counts: { ...status.counts, done: longDoneTasks.length },
    },
    stats: {
        ...stats,
        total: tasks.length + longDoneTasks.length,
        counts: { ...stats.counts, done: longDoneTasks.length },
    },
}

function fixtureData(state: BoardFixtureState, long = false): BoardFixtureData {
    if (long) return longData
    switch (state) {
        case "empty":
            return emptyData
        case "blocked":
            return blockedData
        case "tokens":
            return tokenData
        case "tagged":
            return taggedData
        case "tag-overflow":
            return tagOverflowData
        case "populated":
            return populatedData
    }
}

const ensureResult = {
    ok: true,
    root: status.root,
    initialized: true,
    version: status.engine_version,
    protocol: status.engine_protocol,
    restarted: false,
}

function rpcResult(data: BoardFixtureData, method: string): unknown {
    switch (method) {
        case "ensure":
            return ensureResult
        case "list":
        case "board_tasks":
            return data.tasks
        case "status":
            return data.status
        case "loop_status":
            return loopState
        case "stats":
            return data.stats
        case "quota":
            return quota
        case "sync_status":
            return sync
        case "glossary":
            return structuredClone(glossaryResponse)
        default:
            return undefined
    }
}

export type WorkflowBoardControls = {
    ticks: number
    paused: boolean
    tickCalls: number
    pauseCalls: number
    resumeCalls: number
}

export type WorkflowBoardSnapshot = {
    tasks: BoardTask[]
    status: BoardStatus
    loop: LoopInfo
    loopState: LoopState
    stats: Stats
    quota: QuotaPlan
    sync: SyncStatus
    controls: WorkflowBoardControls
    modelSelections: ModelSelectionView
    calls: Array<{ method: string; params?: Record<string, unknown> }>
}

export type WorkflowBoardPort = BoardDataPort & {
    snapshot(): WorkflowBoardSnapshot
}

const STATUS_KEYS = ["backlog", "ready", "doing", "review", "blocked", "done", "cancelled", "archived"] as const

function countsFor(list: BoardTask[]): Record<string, number> {
    const counts: Record<string, number> = {}
    for (const key of STATUS_KEYS) counts[key] = list.filter((task) => task.status === key).length
    return counts
}

function workflowStatus(list: BoardTask[], controls: WorkflowBoardControls): BoardStatus {
    const counts = countsFor(list)
    const doing = counts.doing
    return {
        root: "/repo",
        counts,
        wip: { doing, max: 3, review: counts.review, load: doing, max_load: 4, mode: "auto" },
        paused: controls.paused,
        paused_reason: controls.paused ? "paused by workflow fixture" : undefined,
        needs_tick: false,
        reasons: [],
        in_flight: [],
        reviews_pending: [],
        delivery_pending: [],
        ready: [],
        blocked: [],
        done_unintegrated: [],
        expired_leases: [],
        generated_at: "2026-01-04T00:00:00Z",
        plugin_version: "0.8.23",
        engine_version: "1.0.0",
        engine_protocol: 4,
    }
}

function workflowLoopInfo(controls: WorkflowBoardControls, session?: string): LoopInfo {
    return session
        ? { paused: controls.paused, ticks: controls.ticks, session, running: true }
        : { paused: controls.paused, ticks: controls.ticks }
}

function workflowLoopState(controls: WorkflowBoardControls): LoopState {
    return {
        ticks: controls.ticks,
        consecutive_failures: 0,
        context_limit: 100000,
        no_progress_backoff_seconds: 30,
        paused: controls.paused,
    }
}

function workflowStats(list: BoardTask[]): Stats {
    return {
        total: list.length,
        counts: countsFor(list),
        throughput_7d: 0,
        review_block_rate: 0,
        blocked_reasons: {},
        active_assumptions: 0,
        by_risk: {},
    }
}

const initialAttachments = new Map<string, AttachmentMetadata[]>([
    [
        "T-0102",
        [
            {
                id: "A-0102-1",
                task_id: "T-0102",
                original_file_name: "diagram.png",
                display_name: "diagram.png",
                media_type: "image/png",
                byte_size: 2048,
                sha256: "1".repeat(64),
                created_at: "2026-01-04T00:00:00Z",
                storage_path: "attachments/T-0102/A-0102-1-diagram.png",
            },
            {
                id: "A-0102-2",
                task_id: "T-0102",
                original_file_name: "notes.txt",
                display_name: "notes.txt",
                media_type: "text/plain",
                byte_size: 12,
                sha256: "2".repeat(64),
                created_at: "2026-01-04T00:00:00Z",
                storage_path: "attachments/T-0102/A-0102-2-notes.txt",
            },
        ],
    ],
])

function decodedByteLength(content: string): number {
    const encoded = content.replace(/=+$/, "")
    return Math.floor((encoded.length * 3) / 4)
}

function textParam(value: unknown, fallback: string): string {
    return typeof value === "string" ? value : fallback
}

/** Owned deterministic board data port used by the real terminal host fixture. */
export function createBoardDataPort(options: BoardDataPortOptions = {}): BoardDataPort {
    const data = fixtureData(options.state ?? "populated", options.long ?? false)
    const loop = options.loop ? { ...loopInfo, ...options.loop } : loopInfo
    let loopSession: string | undefined
    const attachments = new Map<string, AttachmentMetadata[]>(
        [...initialAttachments].map(([taskId, items]) => [taskId, items.map((item) => ({ ...item }))]),
    )
    let addedAttachment = 0
    const selections = initialModelSelections(options)
    const attachmentList = (taskId: string): AttachmentMetadata[] => attachments.get(taskId) ?? []
    const detail = (task: BoardTask): BoardTask & AttachmentTask => {
        const items = attachmentList(task.id).map((item) => ({ ...item }))
        return { ...task, attachments: items, attachment_count: items.length }
    }
    const attachFile = (params?: Record<string, unknown>): AttachmentMetadata => {
        const taskId = textParam(params?.id, "")
        const fileName = textParam(params?.file_name, "attachment.bin")
        const mediaType = textParam(params?.media_type, "") || "application/octet-stream"
        const content = textParam(params?.content, "")
        addedAttachment += 1
        const attachment: AttachmentMetadata = {
            id: `A-${taskId}-added-${addedAttachment}`,
            task_id: taskId,
            original_file_name: fileName,
            display_name: fileName,
            media_type: mediaType,
            byte_size: decodedByteLength(content),
            sha256: String(addedAttachment).padStart(64, "0"),
            created_at: "2026-01-05T00:00:00Z",
            storage_path: `attachments/${taskId}/A-${taskId}-added-${addedAttachment}-${fileName}`,
        }
        attachments.set(taskId, [...attachmentList(taskId), attachment])
        return attachment
    }
    const removeAttachment = (params?: Record<string, unknown>): Record<string, never> => {
        const taskId = textParam(params?.id, "")
        const attachmentId = textParam(params?.attachment_id, "")
        attachments.set(
            taskId,
            attachmentList(taskId).filter((item) => item.id !== attachmentId),
        )
        return {}
    }
    return {
        call(method, params) {
            switch (method) {
                case "show": {
                    const task = data.tasks.find((item) => item.id === params?.id) ?? data.tasks[0]
                    return task ? detail(task) : undefined
                }
                case "attach_file":
                    return attachFile(params)
                case "remove_attachment":
                    return removeAttachment(params)
                case "open_attachment":
                    return { content_base64: "" }
                case "model_selections":
                    return modelSelectionsView(selections)
                case "set_model_selections":
                    return setModelSelections(selections, params)
                case "model_recover":
                    return recoverModelSelections(selections, options)
                case "loop_restart":
                    return restartLoop(options)
                default:
                    return rpcResult(data, method)
            }
        },
        ensure() {
            return { initialized: true }
        },
        loop() {
            return loopSession ? { ...loop, session: loopSession, running: true } : loop
        },
        tick() {
            return { started: false }
        },
        pause() {
            return { paused: false }
        },
        resume() {
            return {}
        },
        restartLoop(input) {
            const previous = typeof input?.expected_session === "string" ? input.expected_session : undefined
            loopSession = "ses_loop_restart"
            return {
                ok: true,
                action: "restarted",
                session: loopSession,
                ...(previous ? { previous_session: previous } : {}),
            }
        },
    }
}

/**
 * Mutable isolated board fixture for click-through workflows. Each instance
 * owns its task list, loop state, and call journal, and can notify an observer
 * (for example the TUI host fixture persisting a snapshot file) after every
 * port operation. The deterministic port above keeps its query data immutable
 * per instance, while each instance owns mutable attachment state for
 * attach_file/remove_attachment and serves attachment detail through show.
 */
export function createWorkflowBoardPort(
    onChange?: (snapshot: WorkflowBoardSnapshot) => void,
    options: WorkflowBoardPortOptions = {},
): WorkflowBoardPort {
    const initialTasks = tasks.map((task) => structuredClone(task))
    initialTasks[1].acceptance = "Acceptance: verify isolated fixture workflow"
    initialTasks[1].body = "Workflow fixture task body"
    const state: {
        tasks: BoardTask[]
        controls: WorkflowBoardControls
        modelSelections: ModelSelectionState
        calls: Array<{ method: string; params?: Record<string, unknown> }>
        nextTask: number
    } = {
        tasks: initialTasks,
        controls: { ticks: 0, paused: false, tickCalls: 0, pauseCalls: 0, resumeCalls: 0 },
        modelSelections: initialModelSelections(options),
        calls: [],
        nextTask: 300,
    }
    let loopSession: string | undefined

    const snapshot = (): WorkflowBoardSnapshot => ({
        tasks: structuredClone(state.tasks),
        status: workflowStatus(state.tasks, state.controls),
        loop: workflowLoopInfo(state.controls, loopSession),
        loopState: workflowLoopState(state.controls),
        stats: workflowStats(state.tasks),
        quota: structuredClone(quota),
        sync: structuredClone(sync),
        controls: { ...state.controls },
        modelSelections: modelSelectionsView(state.modelSelections),
        calls: structuredClone(state.calls),
    })
    const notify = () => {
        if (onChange) onChange(snapshot())
    }
    // Cache query read models until a mutation invalidates them. The real TUI
    // refreshes silently every few seconds; stable references for unchanged
    // state prevent a refresh from recreating rendered cards while a test
    // clicks one, matching the read-only port's stable data references.
    let tasksView: BoardTask[] | undefined
    let controlViews:
        | {
              status: BoardStatus
              loop: LoopInfo
              loopState: LoopState
              stats: Stats
          }
        | undefined
    const taskView = (): BoardTask[] => {
        if (!tasksView) tasksView = state.tasks.map((task) => structuredClone(task))
        return tasksView
    }
    const controlView = () => {
        if (!controlViews) {
            controlViews = {
                status: workflowStatus(state.tasks, state.controls),
                loop: workflowLoopInfo(state.controls, loopSession),
                loopState: workflowLoopState(state.controls),
                stats: workflowStats(state.tasks),
            }
        }
        return controlViews
    }
    const invalidateTasks = () => {
        tasksView = undefined
        controlViews = undefined
    }
    const invalidateControls = () => {
        controlViews = undefined
    }
    const addTask = (params: Record<string, unknown>): { id: string; status: string } => {
        state.nextTask += 1
        const id = `T-${String(state.nextTask).padStart(4, "0")}`
        const title = typeof params.title === "string" ? params.title : ""
        const status = params.ready ? "ready" : "backlog"
        state.tasks.push(
            makeTask({
                id,
                title,
                status,
                acceptance: typeof params.acceptance === "string" ? params.acceptance : undefined,
                touches: [],
                created_at: "2026-01-05T00:00:00Z",
                updated_at: "2026-01-05T00:00:00Z",
            }),
        )
        invalidateTasks()
        return { id, status }
    }
    const claimTask = (params: Record<string, unknown>): BoardTask | undefined => {
        const id = typeof params.id === "string" ? params.id : ""
        const owner = typeof params.owner === "string" ? params.owner : ""
        const task = state.tasks.find((item) => item.id === id)
        if (!task) return undefined
        task.status = "doing"
        task.owner = owner
        task.owner_session = owner
        task.started_at = "2026-01-05T00:00:00Z"
        task.updated_at = "2026-01-05T00:00:00Z"
        invalidateTasks()
        return structuredClone(task)
    }
    const workflowCall = (method: string, params?: Record<string, unknown>): unknown => {
        state.calls.push(params === undefined ? { method } : { method, params: structuredClone(params) })
        switch (method) {
            case "ensure":
                return ensureResult
            case "list":
            case "board_tasks":
                return taskView()
            case "status":
                return controlView().status
            case "show": {
                const tasks = taskView()
                const found = tasks.find((task) => task.id === params?.id) ?? tasks[0]
                return found
            }
            case "loop_status":
                return controlView().loopState
            case "stats":
                return controlView().stats
            case "quota":
                return structuredClone(quota)
            case "sync_status":
                return structuredClone(sync)
            case "rules":
                return structuredClone(rulesResponse)
            case "glossary":
                return structuredClone(glossaryResponse)
            case "add":
                return addTask(params ?? {})
            case "claim":
                return claimTask(params ?? {})
            case "model_selections":
                return modelSelectionsView(state.modelSelections)
            case "set_model_selections":
                return setModelSelections(state.modelSelections, params)
            case "model_recover":
                return recoverModelSelections(state.modelSelections, options)
            case "loop_restart":
                return restartLoop(options)
            default:
                return undefined
        }
    }

    return {
        call(method, params) {
            const result = workflowCall(method, params)
            notify()
            return result
        },
        ensure() {
            notify()
            return { initialized: true }
        },
        loop() {
            notify()
            return workflowLoopInfo(state.controls, loopSession)
        },
        tick() {
            state.controls.ticks += 1
            state.controls.tickCalls += 1
            invalidateControls()
            notify()
            return { started: true }
        },
        pause() {
            state.controls.paused = true
            state.controls.pauseCalls += 1
            invalidateControls()
            notify()
            return { paused: true }
        },
        resume() {
            state.controls.paused = false
            state.controls.resumeCalls += 1
            invalidateControls()
            notify()
            return {}
        },
        restartLoop(input) {
            const previous = typeof input?.expected_session === "string" ? input.expected_session : undefined
            loopSession = "ses_loop_restart"
            invalidateControls()
            notify()
            return {
                ok: true,
                action: "restarted",
                session: loopSession,
                ...(previous ? { previous_session: previous } : {}),
            }
        },
        snapshot,
    }
}

function requestUrl(input: RequestInfo | URL): string {
    if (typeof input === "string") return input
    if (input instanceof URL) return input.href
    return input.url
}

export type BoardRpcInput = {
    method?: string
    params?: Record<string, unknown>
    root?: string
    expected_session?: string
    parent?: string
}

/** Maps one plugin RPC method and input to its deterministic response output. */
export function boardRpcOutput(port: BoardDataPort, method: string, input: BoardRpcInput): unknown {
    switch (method) {
        case "call":
            return { result: port.call(String(input.method), input.params) }
        case "ensure":
            return port.ensure()
        case "loop":
            return port.loop()
        case "tick":
            return port.tick()
        case "pause":
            return port.pause()
        case "resume":
            return port.resume()
        case "restart_loop":
            return port.restartLoop(input)
        default:
            return undefined
    }
}

/**
 * Owned fetch adapter that serves the real OpenCode client's RPC requests
 * from the deterministic board data port without network access.
 */
export function createBoardFetch(port: BoardDataPort): BoardFetch {
    return async (input, init) => {
        const pathname = new URL(requestUrl(input)).pathname
        const prefix = "/api/rpc/oc-fleet/"
        if (!pathname.startsWith(prefix)) return new Response(null, { status: 404 })
        const method = decodeURIComponent(pathname.slice(prefix.length))
        const rawBody = typeof init?.body === "string" ? init.body : "{}"
        const body = JSON.parse(rawBody) as {
            input?: BoardRpcInput
        }
        const payload = body.input ?? {}
        try {
            const output = boardRpcOutput(port, method, payload)
            if (output === undefined) return new Response(null, { status: 404 })
            return new Response(JSON.stringify({ output }), {
                status: 200,
                headers: { "content-type": "application/json" },
            })
        } catch (error) {
            const message = error instanceof Error ? error.message : String(error)
            return new Response(JSON.stringify({ error: { message }, message }), {
                status: 500,
                headers: { "content-type": "application/json" },
            })
        }
    }
}

const RICH_DETAIL_ACCEPTANCE = Array.from({ length: 30 }, (_, index) => `Acceptance line ${index}`).join("\n")

const RICH_DETAIL_CHECKPOINT = [
    "",
    "[2026-01-02T03:04:05Z] Planned the change",
    ...Array.from({ length: 8 }, (_, index) => `Planning note ${index}`),
    "NEXT: write the failing test",
    "",
    "[2026-01-02T04:05:06Z] Implemented the change",
    "NEXT: run the gates",
    "",
    "[2026-01-02T05:06:07Z] Gates are green",
].join("\n")

/**
 * Populated board whose "Backlog beta" detail carries every optional field, with
 * acceptance and checkpoint text far taller than the dialog.
 */
export function createRichDetailPort(): BoardDataPort {
    const base = createBoardDataPort()
    return {
        ...base,
        call(method, params) {
            const result = base.call(method, params)
            if (method !== "show" || params?.id !== "T-0102") return result
            return {
                ...(result as BoardTask),
                title: "Backlog beta with a deliberately long title that has to wrap beside the dialog actions",
                body: "Rich description first line\nRich description second line",
                acceptance: RICH_DETAIL_ACCEPTANCE,
                checkpoint: RICH_DETAIL_CHECKPOINT,
                touches: ["plugin/gui/view.js", "plugin/gui/board-model.js", "plugin/test/board-model.test.ts"],
                deps: ["T-0101", "T-0201"],
                reviews: [{ verdict: "APPROVE", model_family: "primary", summary: "Reads well" }],
            }
        },
    }
}
