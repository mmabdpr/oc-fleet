import type { BoardStatus, Delivery, LoopInfo, LoopState, QuotaPlan, Stats, SyncStatus } from "./tui-types"
import { publicText } from "./public-copy.ts"
import { deliveryBar, deliverySummary, formatMinutes, formatWhen, truncate } from "./tui-format.ts"

export const TASK_DETAIL_SECTIONS = [
    { id: "metadata", title: "Metadata" },
    { id: "blocked", title: "Blocked reason" },
    { id: "acceptance", title: "Acceptance criteria" },
    { id: "checkpoint", title: "Checkpoint" },
    { id: "description", title: "Description" },
    { id: "dependencies", title: "Dependencies" },
    { id: "children", title: "Children" },
    { id: "reviews", title: "Reviews" },
    { id: "verification", title: "Verification" },
    { id: "delivery", title: "Delivery" },
    { id: "sync", title: "Remote sync" },
    { id: "events", title: "Activity" },
] as const

export type TaskDetailSectionId = (typeof TASK_DETAIL_SECTIONS)[number]["id"]

/** A column sort key shared by the TUI and GUI board surfaces. */
export type SortKey = "priority" | "created" | "updated" | "completed" | "started" | "title" | "size" | "topological"

/** A sort menu choice, including the default (engine order) entry. */
export type SortChoice = "default" | SortKey

export type SortDirection = "asc" | "desc"

/** One column's selected sort. */
export type ColumnSort = { key: SortKey; direction: SortDirection }

/** The chosen sort per board column id; an absent column keeps the engine order. */
export type ColumnSorts = Record<string, ColumnSort | undefined>

/** The shared sort keys, in menu order, with their full and short labels. */
export const SORT_CHOICES: ReadonlyArray<{ id: SortChoice; label: string; short: string }> = [
    { id: "default", label: "Default order", short: "Sort" },
    { id: "priority", label: "Priority", short: "P" },
    { id: "created", label: "Created", short: "Created" },
    { id: "updated", label: "Last changed", short: "Changed" },
    { id: "completed", label: "Completed", short: "Done" },
    { id: "started", label: "Started", short: "Started" },
    { id: "title", label: "Title", short: "Title" },
    { id: "size", label: "Size", short: "Size" },
    { id: "topological", label: "Topological sort", short: "Topo" },
]

const SORT_COLUMN_TITLES: Readonly<Record<string, string>> = {
    backlog: "Backlog",
    ready: "Ready",
    doing: "In progress",
    review: "Review",
    blocked: "Blocked",
    done: "Done",
    cancelled: "Cancelled",
    archived: "Archived",
    all: "All",
}

/** Consistent Title Case dialog title for a column's sort picker. */
export function sortDialogTitle(column: string): string {
    const title = SORT_COLUMN_TITLES[column] ?? column.charAt(0).toUpperCase() + column.slice(1)
    return `Sort ${title}`
}

/** Unambiguous label for the control that links per-column sorts together. */
export function sortLinkLabel(sync: boolean): string {
    return sync ? "Link sorts: on" : "Link sorts: off"
}

/**
 * The sort choices that make sense for tasks in each board column, in menu
 * order. Columns not listed here allow every sort choice.
 *
 * Backlog and ready tasks have not started or completed, so their started and
 * completed times are not offered. In-flight columns offer started time but not
 * completed time; done and archived tasks may have both.
 */
export const COLUMN_SORT_CHOICES: Readonly<Record<string, readonly SortChoice[]>> = {
    backlog: ["default", "priority", "created", "updated", "title", "size", "topological"],
    ready: ["default", "priority", "created", "updated", "title", "size", "topological"],
    doing: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
    review: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
    blocked: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
    done: ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
    cancelled: ["default", "priority", "created", "updated", "started", "title", "size", "topological"],
    archived: ["default", "priority", "created", "updated", "completed", "started", "title", "size", "topological"],
}

const SIZE_RANK: Record<string, number> = { XS: 0, S: 1, M: 2, L: 3 }

export function sortKeyLabel(choice: SortChoice): string {
    return SORT_CHOICES.find((item) => item.id === choice)!.label
}

export function sortKeyShort(choice: SortChoice): string {
    return SORT_CHOICES.find((item) => item.id === choice)!.short
}

/** The natural first direction for a key: newest-first times, highest-first priority, ascending text and size. */
export function defaultDirection(key: SortKey): SortDirection {
    switch (key) {
        case "priority":
        case "created":
        case "updated":
        case "completed":
        case "started":
            return "desc"
        default:
            return "asc"
    }
}

export function otherDirection(direction: SortDirection): SortDirection {
    return direction === "asc" ? "desc" : "asc"
}

export function directionGlyph(direction: SortDirection): string {
    return direction === "asc" ? "↑" : "↓"
}

/** Compact labeled direction glyph shown on sort controls. */
export function directionHint(direction: SortDirection): string {
    return direction === "asc" ? "Asc ↑" : "Desc ↓"
}

export function columnSort(sorts: ColumnSorts | undefined, column: string): ColumnSort | undefined {
    return sorts?.[column]
}

/** The slice of a task the shared sort needs; both surfaces' read models satisfy it. */
export type SortableTask = {
    id: string
    title: string
    priority: number
    size: string
    deps?: readonly string[]
    created_at?: string | null
    updated_at?: string | null
    completed_at?: string | null
    started_at?: string | null
}

/** Warning shown when topological ordering encounters a dependency cycle. */
export const TOPOLOGICAL_CYCLE_WARNING = "Dependency cycle detected; order within the cycle uses priority"

export type TopologicalTask = {
    id: string
    priority: number
    deps?: readonly string[]
}

export type TopologicalOrder = {
    ids: string[]
    hasCycle: boolean
}

function taskPriority(task: TopologicalTask): number {
    return Number.isFinite(task.priority) ? task.priority : Number.NEGATIVE_INFINITY
}

function compareTopologyPriority(left: TopologicalTask, right: TopologicalTask): number {
    const leftPriority = taskPriority(left)
    const rightPriority = taskPriority(right)
    if (leftPriority !== rightPriority) return leftPriority > rightPriority ? -1 : 1
    return left.id < right.id ? -1 : 1
}

/**
 * Orders every task prerequisites-first. Independent ready components are
 * chosen by highest finite priority then smallest ordinal id; cycle members
 * use the same keys. Missing dependency ids are ignored and all rows remain.
 */
export function topologicalOrder(tasks: readonly TopologicalTask[]): TopologicalOrder {
    const count = tasks.length
    if (count === 0) return { ids: [], hasCycle: false }
    const idToIndex = new Map<string, number>()
    for (let index = 0; index < count; index += 1) {
        const task = tasks[index]
        if (!idToIndex.has(task.id)) idToIndex.set(task.id, index)
    }
    const adjacency: Array<Set<number>> = Array.from({ length: count }, () => new Set<number>())
    const reverse: Array<Set<number>> = Array.from({ length: count }, () => new Set<number>())
    const selfLoops = new Array<boolean>(count).fill(false)
    for (let index = 0; index < count; index += 1) {
        const task = tasks[index]
        for (const dep of task.deps ?? []) {
            if (dep === task.id) selfLoops[index] = true
            const prerequisite = idToIndex.get(dep)
            if (prerequisite === undefined || prerequisite === index) continue
            adjacency[prerequisite].add(index)
            reverse[index].add(prerequisite)
        }
    }

    const visited = new Array<boolean>(count).fill(false)
    const finishOrder: number[] = []
    for (let start = 0; start < count; start += 1) {
        if (visited[start]) continue
        const stack: Array<{ node: number; neighbors: number[]; next: number }> = [
            { node: start, neighbors: [...adjacency[start]], next: 0 },
        ]
        visited[start] = true
        while (stack.length > 0) {
            const frame = stack[stack.length - 1]
            if (frame.next < frame.neighbors.length) {
                const neighbor = frame.neighbors[frame.next]
                frame.next += 1
                if (!visited[neighbor]) {
                    visited[neighbor] = true
                    stack.push({ node: neighbor, neighbors: [...adjacency[neighbor]], next: 0 })
                }
            } else {
                finishOrder.push(frame.node)
                stack.pop()
            }
        }
    }

    const component = new Array<number>(count).fill(-1)
    const members: number[][] = []
    for (let cursor = finishOrder.length - 1; cursor >= 0; cursor -= 1) {
        const start = finishOrder[cursor]
        if (component[start] !== -1) continue
        const componentId = members.length
        const group: number[] = []
        const stack = [start]
        component[start] = componentId
        while (stack.length > 0) {
            const node = stack.pop()!
            group.push(node)
            for (const neighbor of reverse[node]) {
                if (component[neighbor] === -1) {
                    component[neighbor] = componentId
                    stack.push(neighbor)
                }
            }
        }
        members.push(group)
    }

    const componentPriority: number[] = []
    const componentMinId: string[] = []
    let hasCycle = false
    for (let componentId = 0; componentId < members.length; componentId += 1) {
        const group = members[componentId]
        let priority = Number.NEGATIVE_INFINITY
        let minId = tasks[group[0]].id
        const cyclic = group.length > 1 || group.some((member) => selfLoops[member])
        if (cyclic) hasCycle = true
        for (const member of group) {
            const task = tasks[member]
            priority = Math.max(priority, taskPriority(task))
            if (task.id < minId) minId = task.id
        }
        componentPriority.push(priority)
        componentMinId.push(minId)
    }

    const componentAdjacency: Array<Set<number>> = Array.from({ length: members.length }, () => new Set<number>())
    const indegree = new Array<number>(members.length).fill(0)
    for (let node = 0; node < count; node += 1) {
        const from = component[node]
        for (const neighbor of adjacency[node]) {
            const to = component[neighbor]
            if (from === to || componentAdjacency[from].has(to)) continue
            componentAdjacency[from].add(to)
            indegree[to] += 1
        }
    }

    const before = (left: number, right: number): boolean => {
        const leftPriority = componentPriority[left]
        const rightPriority = componentPriority[right]
        if (leftPriority !== rightPriority) return leftPriority > rightPriority
        return componentMinId[left] < componentMinId[right]
    }
    const heap: number[] = []
    const push = (value: number) => {
        heap.push(value)
        let index = heap.length - 1
        while (index > 0) {
            const parent = Math.floor((index - 1) / 2)
            if (!before(heap[index], heap[parent])) break
            ;[heap[index], heap[parent]] = [heap[parent], heap[index]]
            index = parent
        }
    }
    const pop = (): number => {
        const top = heap[0]
        const last = heap.pop()!
        if (heap.length > 0) {
            heap[0] = last
            let index = 0
            while (true) {
                const left = index * 2 + 1
                const right = left + 1
                let smallest = index
                if (left < heap.length && before(heap[left], heap[smallest])) smallest = left
                if (right < heap.length && before(heap[right], heap[smallest])) smallest = right
                if (smallest === index) break
                ;[heap[index], heap[smallest]] = [heap[smallest], heap[index]]
                index = smallest
            }
        }
        return top
    }
    for (let componentId = 0; componentId < members.length; componentId += 1) {
        if (indegree[componentId] === 0) push(componentId)
    }
    const ids: string[] = []
    while (heap.length > 0) {
        const componentId = pop()
        const orderedMembers = [...members[componentId]].sort((left, right) =>
            compareTopologyPriority(tasks[left], tasks[right]),
        )
        for (const member of orderedMembers) ids.push(tasks[member].id)
        for (const neighbor of componentAdjacency[componentId]) {
            indegree[neighbor] -= 1
            if (indegree[neighbor] === 0) push(neighbor)
        }
    }
    return { ids, hasCycle }
}

/** Whether any column's effective sort is topological. */
export function topologicalSortActive(sorts?: ColumnSorts): boolean {
    return Object.values(sorts ?? {}).some((sort) => sort?.key === "topological")
}

/** Returns the cycle warning when any effective column uses topological sort. */
export function topologicalSortWarning(tasks: readonly TopologicalTask[], sorts?: ColumnSorts): string {
    if (!topologicalSortActive(sorts)) return ""
    return topologicalOrder(tasks).hasCycle ? TOPOLOGICAL_CYCLE_WARNING : ""
}

/** Maps each task id to its position in one full-snapshot topological order. */
export function topologicalRank(tasks: readonly TopologicalTask[]): Map<string, number> {
    const rank = new Map<string, number>()
    topologicalOrder(tasks).ids.forEach((id, index) => {
        if (!rank.has(id)) rank.set(id, index)
    })
    return rank
}

/** Orders tasks by a precomputed topological rank without mutating the input. */
export function orderByTopology<T extends SortableTask>(tasks: readonly T[], rank: ReadonlyMap<string, number>): T[] {
    return tasks
        .map((task) => ({ task, rank: rank.get(task.id)! }))
        .sort((left, right) => left.rank - right.rank)
        .map((entry) => entry.task)
}

function sortValue(task: SortableTask, key: SortKey): string | number | undefined {
    switch (key) {
        case "priority":
            return Number.isFinite(task.priority) ? task.priority : undefined
        case "created":
            return task.created_at || undefined
        case "updated":
            return task.updated_at || undefined
        case "completed":
            return task.completed_at || undefined
        case "started":
            return task.started_at || undefined
        case "title":
            return task.title.toLowerCase()
        case "size":
            return SIZE_RANK[task.size]
    }
}

function compareValues(
    left: string | number | undefined,
    right: string | number | undefined,
    direction: SortDirection,
): number {
    if (left === undefined) return right === undefined ? 0 : 1
    if (right === undefined) return -1
    const comparison =
        typeof left === "number" && typeof right === "number"
            ? left - right
            : String(left) < String(right)
              ? -1
              : String(left) > String(right)
                ? 1
                : 0
    const normalized = comparison < 0 ? -1 : comparison > 0 ? 1 : 0
    return direction === "asc" ? normalized : -normalized
}

function compareTasks(left: SortableTask, right: SortableTask, sort: ColumnSort): number {
    const comparison = compareValues(sortValue(left, sort.key), sortValue(right, sort.key), sort.direction)
    if (comparison !== 0) return comparison
    return left.id < right.id ? -1 : left.id > right.id ? 1 : 0
}

/**
 * Sorts a copy of the tasks for one column. A missing sort (or the default
 * choice) returns the same order the engine sent; board state is never mutated.
 */
export function sortTasks<T extends SortableTask>(tasks: readonly T[], sort?: ColumnSort | null): T[] {
    if (!sort) return [...tasks]
    if (sort.key === "topological") return orderByTopology(tasks, topologicalRank(tasks))
    return [...tasks].sort((left, right) => compareTasks(left, right, sort))
}

/** Replaces one column's sort, or clears it for the default engine order. */
export function withColumnSort(sorts: ColumnSorts, column: string, sort?: ColumnSort): ColumnSorts {
    if (!sort) {
        const next = { ...sorts }
        delete next[column]
        return next
    }
    return { ...sorts, [column]: sort }
}

/** Flips a sorted column's direction; a default-ordered column is left alone. */
export function toggledColumnSorts(sorts: ColumnSorts, column: string): ColumnSorts {
    const sort = sorts[column]
    if (!sort || sort.key === "topological") return sorts
    return { ...sorts, [column]: { ...sort, direction: otherDirection(sort.direction) } }
}

/** The shared sort state for a board surface. */
export type SortState = {
    /** Whether one chosen sort applies to every column. Enabled by default. */
    sync: boolean
    /** The active sort reused across columns when sync is enabled. */
    active: ColumnSort | undefined
    /** The effective sort for each column id. */
    columns: ColumnSorts
}

/** The default sort on load: most recently changed tasks first. */
export const DEFAULT_SORT: ColumnSort = { key: "updated", direction: "desc" }

function sortedColumns(sort: ColumnSort, existing: ColumnSorts): ColumnSorts {
    const next: ColumnSorts = {}
    for (const column of [...Object.keys(COLUMN_SORT_CHOICES), ...Object.keys(existing)]) {
        next[column] = { ...sort }
    }
    return next
}

/** The initial sort state: latest change first on every column, with sync on. */
export function defaultSortState(): SortState {
    return { sync: true, active: { ...DEFAULT_SORT }, columns: sortedColumns(DEFAULT_SORT, {}) }
}

/**
 * Applies a sort choice to one column. While sync is on the same key and
 * direction apply to every column; while sync is off only the named column
 * changes. An omitted direction uses the key's sensible default.
 */
export function applyColumnSort(
    state: SortState,
    column: string,
    choice: SortChoice,
    direction?: SortDirection,
): SortState {
    if (choice === "default") {
        if (state.sync) return { ...state, active: undefined, columns: {} }
        return { ...state, active: undefined, columns: withColumnSort(state.columns, column) }
    }
    const sort: ColumnSort = {
        key: choice,
        direction: choice === "topological" ? "asc" : (direction ?? defaultDirection(choice)),
    }
    if (state.sync) return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
    return { ...state, active: sort, columns: withColumnSort(state.columns, column, sort) }
}

/** Flips a column's direction, applying the same flip to every column while synced. */
export function flipColumnSort(state: SortState, column: string): SortState {
    const current = columnSort(state.columns, column)
    if (!current || current.key === "topological") return state
    const sort: ColumnSort = { ...current, direction: otherDirection(current.direction) }
    if (state.sync) return { ...state, active: sort, columns: sortedColumns(sort, state.columns) }
    return { ...state, active: sort, columns: withColumnSort(state.columns, column, sort) }
}

/** Toggles cross-column sync; turning it on reapplies the active sort to every column. */
export function toggleSortSync(state: SortState): SortState {
    if (state.sync) return { ...state, sync: false }
    if (!state.active) return { ...state, sync: true, columns: {} }
    return { ...state, sync: true, columns: sortedColumns(state.active, state.columns) }
}

/** Menu options for the shared sort key picker, optionally filtered for a column. */
export function sortChoiceOptions(column?: string): Array<{ id: SortChoice; label: string }> {
    const allowed =
        column === undefined ? undefined : (COLUMN_SORT_CHOICES[column] ?? SORT_CHOICES.map((item) => item.id))
    return SORT_CHOICES.filter((item) => !allowed || allowed.includes(item.id)).map(({ id, label }) => ({ id, label }))
}

/** Menu options for the shared direction picker. */
export function sortDirectionOptions(): Array<{ id: SortDirection; label: string }> {
    return [
        { id: "asc", label: "Ascending ↑" },
        { id: "desc", label: "Descending ↓" },
    ]
}

export type AttachmentMetadata = {
    id: string
    task_id: string
    original_file_name: string
    display_name: string
    media_type: string
    byte_size: number
    sha256: string
    created_at: string
    storage_path: string
}

export type AttachmentTask = {
    id: string
    attachments?: AttachmentMetadata[]
    attachment_count?: number
}

/** Number of attachments known to a task detail payload. */
export function attachmentCount(task: AttachmentTask): number {
    return task.attachments?.length ?? task.attachment_count ?? 0
}

/** Human-readable byte size for attachment metadata. */
export function attachmentSize(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
    return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`
}

/** Deterministic attachment rows shared by the TUI render and tests. */
export function attachmentRows(attachments: readonly AttachmentMetadata[]): string[] {
    return attachments.map(
        (attachment) =>
            `${attachment.id} · ${attachment.display_name} · ${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`,
    )
}

/** Absolute path of a stored attachment under a board root. */
export function attachmentPath(root: string, storagePath: string): string {
    return `${root.replace(/\/+$/, "")}/${storagePath.replace(/^\/+/, "")}`
}

export type DetailMetaTask = {
    priority: number
    size: string
    risk: string
    parent_id?: string
    owner?: string
    lease_until?: string
    created_at: string
    updated_at: string
    completed_at?: string
    integrated_at?: string
    head_sha?: string
    branch?: string
    touches?: string[]
    attempts: number
    delivery?: Delivery
    sync_reference?: string
}

export type DetailMetaRowId =
    | "priority"
    | "size"
    | "risk"
    | "parent"
    | "owner"
    | "lease"
    | "created"
    | "updated"
    | "completed"
    | "integrated"
    | "head"
    | "branch"
    | "touches"
    | "attempts"
    | "remote_reference"

export type DetailMetaGroupId = "task" | "timeline" | "code" | "tracking"

export type DetailMetaRow = {
    id: DetailMetaRowId
    label: string
    value: string
    /** Task id to open when the row is a link, otherwise empty. */
    linkId: string
}

export type DetailMetaGroup = {
    id: DetailMetaGroupId
    title: string
    rows: DetailMetaRow[]
}

/**
 * One grouped metadata row set shared by both board surfaces. Delivery facts
 * belong to the Delivery section, so they never appear among these rows.
 */
export function detailMetaGroups(task: DetailMetaTask, currentId?: string): DetailMetaGroup[] {
    const row = (id: DetailMetaRowId, label: string, value: string): DetailMetaRow => ({
        id,
        label,
        value,
        linkId: id === "parent" && value !== "—" && value !== currentId ? value : "",
    })
    return [
        {
            id: "task",
            title: "Task",
            rows: [
                row("priority", "Priority", `P${task.priority}`),
                row("size", "Size", task.size || "—"),
                row("risk", "Risk", task.risk || "—"),
                row("parent", "Parent", task.parent_id || "—"),
                row("owner", "Owner", task.owner || "—"),
                row("lease", "Lease", task.lease_until ? formatWhen(task.lease_until) : "—"),
            ],
        },
        {
            id: "timeline",
            title: "Timeline",
            rows: [
                row("created", "Created", formatWhen(task.created_at)),
                row("updated", "Updated", formatWhen(task.updated_at)),
                row("completed", "Completed", task.completed_at ? formatWhen(task.completed_at) : "—"),
                row("integrated", "Integrated", task.integrated_at ? formatWhen(task.integrated_at) : "—"),
            ],
        },
        {
            id: "code",
            title: "Code",
            rows: [
                row("head", "Head", truncate(task.head_sha || "—", 16)),
                row("branch", "Branch", task.branch || "—"),
                row("touches", "Touches", (task.touches || []).join(", ") || "—"),
            ],
        },
        {
            id: "tracking",
            title: "Tracking",
            rows: [
                row("attempts", "Attempts", String(task.attempts ?? "—")),
                row("remote_reference", "Remote reference", task.sync_reference || "—"),
            ],
        },
    ]
}

export type TaskDetailModel = DetailMetaTask & {
    id: string
    title: string
    status: string
    body?: string
    acceptance?: string
    checkpoint?: string
    blocked_reason?: string
    attachments?: AttachmentMetadata[]
    attachment_count?: number
    deps: string[]
    children?: Array<{ id: string; title: string; status: string }>
    reviews?: Array<{ verdict: string; model_family: string; summary: string; at: string }>
    verifications?: Array<{ status: string; evidence: string; at: string }>
    events?: Array<{ kind: string; actor?: string; at: string }>
}

export function detailMeta(task: DetailMetaTask): Array<[string, string]> {
    return detailMetaGroups(task).flatMap((group) => group.rows.map((row): [string, string] => [row.label, row.value]))
}

export function detailSectionIds(task: TaskDetailModel): TaskDetailSectionId[] {
    return TASK_DETAIL_SECTIONS.filter((section) => {
        switch (section.id) {
            case "blocked":
                return Boolean(task.blocked_reason)
            case "acceptance":
                return Boolean(task.acceptance?.trim())
            case "checkpoint":
                return Boolean(task.checkpoint?.trim())
            case "description":
                return Boolean(task.body?.trim())
            case "dependencies":
                return task.deps.length > 0
            case "children":
                return (task.children?.length ?? 0) > 0
            case "reviews":
                return (task.reviews?.length ?? 0) > 0
            case "verification":
                return (task.verifications?.length ?? 0) > 0
            case "delivery":
                return Boolean(task.delivery)
            case "sync":
                return Boolean(task.sync_reference)
            case "events":
                return (task.events?.length ?? 0) > 0
            default:
                return true
        }
    }).map((section) => section.id)
}

export function deliveryView(delivery?: Delivery) {
    if (!delivery) return undefined
    return {
        summary: deliverySummary(delivery),
        bar: deliveryBar(delivery, 10),
        url: delivery.url ?? "",
        checks: `${delivery.checks_passing ?? 0}/${delivery.checks_total ?? 0} passing · ${delivery.checks_pending ?? 0} pending · ${delivery.checks_failing ?? 0} failing`,
        review: delivery.review_state ?? "?",
        merge: delivery.merged ? "MERGED" : (delivery.mergeable ?? delivery.merge_state ?? "?"),
        merged: Boolean(delivery.merged),
        baseBranch: delivery.base_branch,
        stackParentId: delivery.stack_parent_id,
        stackOrder: delivery.stack_order,
        stack: deliveryStack(delivery),
    }
}

export type DeliveryStackFields = {
    base_branch?: string
    stack_parent_id?: string
    stack_order?: number
}

/**
 * Delivery base and stack position for stacked deliveries. A single-root task
 * has no stack parent, so the helper returns undefined and the renderers keep
 * their existing single-task output.
 */
export function deliveryStack(delivery?: DeliveryStackFields): string | undefined {
    if (!delivery?.stack_parent_id) return undefined
    const base = delivery.base_branch ? `base ${delivery.base_branch}` : "base ?"
    const order = delivery.stack_order ? `#${delivery.stack_order}` : "#?"
    return `${base} · stack ${delivery.stack_parent_id} ${order}`
}

export function syncView(status?: SyncStatus) {
    if (!status) return { summary: "sync —", configured: false, flags: [] as string[] }
    if (!status.config_exists) return { summary: "sync not configured", configured: false, flags: [] as string[] }
    return {
        summary: `sync ${status.config.provider}/${status.config.mode} ${status.config.enabled ? "on" : "off"} · ${status.link_count} links · ${status.state.conflicts} conflicts`,
        configured: true,
        flags: [
            `import_new=${status.config.import_new}`,
            `export_new=${status.config.export_new}`,
            `close_remote_on_done=${status.config.close_remote_on_done}`,
            `conflict_policy=${status.config.conflict_policy}`,
            `mapping=${
                Object.entries(status.config.mapping ?? {})
                    .map(([key, value]) => `${key}:${value}`)
                    .join(",") || "—"
            }`,
        ],
    }
}

export function loopView(loop?: LoopInfo | null, state?: LoopState | null) {
    const pausedReason = state?.paused_reason ?? loop?.paused_reason
    return {
        running: Boolean(loop?.running),
        session: loop?.session,
        parent: loop?.parent,
        phase: state?.phase ?? (loop?.running ? "running" : "idle"),
        ticks: state?.ticks ?? loop?.ticks ?? 0,
        failures: state?.consecutive_failures ?? 0,
        pausedReason: publicText(pausedReason, "") || undefined,
        next: state?.next_tick_at,
        backoffSeconds: state?.no_progress_backoff_seconds ?? 0,
    }
}

export function quotaView(quota?: QuotaPlan | null) {
    if (!quota) return "quota —"
    const selected = quota.selected?.map((item) => item.family).join("+")
    const reason = publicText(quota.reason, "")
    return selected
        ? `quota ${selected}${quota.degraded ? " degraded" : ""}`
        : `quota ${quota.degraded ? "degraded" : "healthy"}${reason ? ` · ${reason}` : ""}`
}

export function statsView(stats?: Stats | null) {
    return {
        throughput: `${stats?.throughput_7d ?? 0}/7d`,
        cycle: formatMinutes(stats?.cycle_time_median_minutes),
        reviewBlockRate: `${Math.round((stats?.review_block_rate ?? 0) * 100)}%`,
        assumptions: stats?.active_assumptions ?? 0,
        blockedReasons: Object.entries(stats?.blocked_reasons ?? {}),
    }
}

export function statusView(status?: BoardStatus | null) {
    return {
        counts: status?.counts ?? {},
        wip: status?.wip,
        paused: Boolean(status?.paused),
        pausedReason: publicText(status?.paused_reason, "") || undefined,
        needsTick: Boolean(status?.needs_tick),
        reasons: (status?.reasons ?? []).map((reason) => publicText(reason, "")).filter(Boolean),
        capacity: publicText(status?.capacity?.reason, "capacity unknown"),
    }
}

/** Deterministic text snapshot shared by TUI render tests and CLI diagnostics. */
export function renderTaskDetail(task: TaskDetailModel): string[] {
    const lines = [`${task.id} · ${task.title}`, `${task.status} · P${task.priority} · ${task.size}/${task.risk}`]
    for (const [label, value] of detailMeta(task)) lines.push(`${label}: ${value}`)
    const attachments = task.attachments ?? []
    if (attachments.length > 0) {
        lines.push("## Attachments")
        for (const row of attachmentRows(attachments)) lines.push(`- ${row}`)
    }
    for (const section of TASK_DETAIL_SECTIONS) {
        if (section.id === "metadata" || section.id === "dependencies" || section.id === "children") continue
        if (!detailSectionIds(task).includes(section.id)) continue
        lines.push(`## ${section.title}`)
        // detailSectionIds admits these sections only when their payload exists.
        if (section.id === "reviews") {
            for (const review of task.reviews!) {
                lines.push(
                    `- ${review.verdict} ${review.model_family} ${formatWhen(review.at)} · ${truncate(review.summary, 100)}`,
                )
            }
        } else if (section.id === "verification") {
            for (const item of task.verifications!)
                lines.push(`- ${item.status} ${formatWhen(item.at)} · ${truncate(item.evidence, 100)}`)
        } else if (section.id === "events") {
            for (const event of task.events!.slice(-10))
                lines.push(`- ${formatWhen(event.at)} ${event.kind}${event.actor ? ` · ${event.actor}` : ""}`)
        } else if (section.id === "delivery") {
            lines.push(`- ${deliverySummary(task.delivery)}`)
            lines.push(`- ${deliveryBar(task.delivery, 10)}`)
            const stack = deliveryStack(task.delivery)
            if (stack) lines.push(`- ${stack}`)
        } else if (section.id === "sync") {
            lines.push(`- ${task.sync_reference}`)
        } else if (section.id === "blocked") {
            lines.push(`- ${task.blocked_reason}`)
        } else {
            const value =
                section.id === "acceptance"
                    ? task.acceptance
                    : section.id === "checkpoint"
                      ? task.checkpoint
                      : task.body
            lines.push(...value!.split("\n"))
        }
    }
    return lines
}
