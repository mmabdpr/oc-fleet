import type { BoardTask, Postmortem, ProjectRule, SyncPlan, SyncStatus } from "./tui-types"
import type { AttachmentMetadata, AttachmentTask } from "./ui-model.ts"
import { attachmentPath, attachmentSize } from "./ui-model.ts"

export type AttachmentPick = {
    file_name: string
    media_type: string
    content: string
}

export type AttachmentFile = {
    name: string
    type: string
    arrayBuffer(): Promise<ArrayBuffer>
}

export type AttachmentInput = {
    files: ArrayLike<AttachmentFile> | null
    value: string
}

const ATTACHMENT_MEDIA_TYPES: Record<string, string> = {
    png: "image/png",
    jpg: "image/jpeg",
    jpeg: "image/jpeg",
    gif: "image/gif",
    webp: "image/webp",
    pdf: "application/pdf",
    json: "application/json",
    txt: "text/plain",
    md: "text/markdown",
    csv: "text/csv",
}

/** Map a filename extension to one of the board's allowed media types. */
export function mediaTypeForFile(fileName: string): string {
    const dot = fileName.lastIndexOf(".")
    if (dot < 0) return ""
    return ATTACHMENT_MEDIA_TYPES[fileName.slice(dot + 1).toLowerCase()] ?? ""
}

/** Base64-encode bytes without relying on Node's Buffer in the renderer. */
export function base64FromBytes(bytes: Uint8Array): string {
    let binary = ""
    for (const byte of bytes) binary += String.fromCharCode(byte)
    return btoa(binary)
}

export function attachmentPick(fileName: string, mediaType: string, bytes: Uint8Array): AttachmentPick {
    return {
        file_name: fileName,
        media_type: mediaType || mediaTypeForFile(fileName),
        content: base64FromBytes(bytes),
    }
}

export async function readPickedFile(file: AttachmentFile): Promise<AttachmentPick> {
    return attachmentPick(file.name, file.type, new Uint8Array(await file.arrayBuffer()))
}

/** Read the pending file from a file input, clearing it so the same file can be picked again. */
export async function readPickedFileFromInput(input: AttachmentInput): Promise<AttachmentPick | undefined> {
    const file = input.files?.[0]
    input.value = ""
    if (!file) return undefined
    return await readPickedFile(file)
}

export async function pickAttachmentFromInput(
    input: AttachmentInput,
    add?: (pick: AttachmentPick) => void | Promise<void>,
): Promise<void> {
    const pick = await readPickedFileFromInput(input)
    if (pick && add) await add(pick)
}

/** Build a platform opener for a stored attachment; the process boundary is injected. */
export function storedFileOpener(
    platform: string,
    run: (command: string, args: string[]) => void,
): (path: string) => void {
    if (platform === "darwin") return (path) => run("open", [path])
    if (platform === "win32") return (path) => run("cmd", ["/c", "start", "", path])
    return (path) => run("xdg-open", [path])
}

/** Resolve an attachment's absolute path lazily and hand it to the platform opener. */
export function storedAttachmentRevealer(
    root: () => string,
    reveal: (path: string) => void,
): (attachment: AttachmentMetadata) => void {
    return (attachment) => reveal(attachmentPath(root(), attachment.storage_path))
}

/** Prompt for a local path and read it through an injected filesystem port. */
export function createLocalAttachmentPicker(ports: {
    prompt(
        title: string,
        options?: { description?: string; placeholder?: string; value?: string },
    ): Promise<string | undefined>
    read(path: string): Promise<Uint8Array>
    fileName(path: string): string
}): () => Promise<AttachmentPick | undefined> {
    return async () => {
        const path = await ports.prompt("Attachment path", { placeholder: "/path/to/file" })
        if (path === undefined) return undefined
        const trimmed = path.trim()
        if (!trimmed) return undefined
        return attachmentPick(ports.fileName(trimmed), "", await ports.read(trimmed))
    }
}

export async function listAttachments(api: ActionApi, task: AttachmentTask): Promise<AttachmentMetadata[]> {
    return (await api.call("attachments", { id: task.id })) as AttachmentMetadata[]
}

export async function selectAttachment(
    api: ActionApi,
    task: AttachmentTask,
    title = "Select attachment",
): Promise<AttachmentMetadata | undefined> {
    const attachments = await listAttachments(api, task)
    if (attachments.length === 0) {
        api.toast(`${task.id} has no attachments`, "info")
        return undefined
    }
    const id = await api.select(
        title,
        attachments.map((attachment) => ({
            value: attachment.id,
            title: attachment.display_name,
            description: `${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`,
        })),
    )
    return attachments.find((attachment) => attachment.id === id)
}

export async function addAttachment(api: ActionApi, task: AttachmentTask, pick: AttachmentPick): Promise<void> {
    await api.call("attach_file", {
        id: task.id,
        file_name: pick.file_name,
        media_type: pick.media_type,
        content: pick.content,
    })
    api.toast(`${task.id} attachment added`, "success")
}

export async function openAttachment(
    api: ActionApi,
    task: AttachmentTask,
    attachment: AttachmentMetadata,
    reveal?: (attachment: AttachmentMetadata) => Promise<void> | void,
): Promise<void> {
    const opened = (await api.call("open_attachment", {
        id: task.id,
        attachment_id: attachment.id,
    })) as { content_base64?: string } | undefined
    if (reveal) {
        await reveal(attachment)
        return
    }
    await api.alert(
        `Attachment ${attachment.display_name}`,
        [
            `${attachment.media_type} · ${attachmentSize(attachment.byte_size)}`,
            `sha256 ${attachment.sha256}`,
            `stored ${attachment.storage_path}`,
            `bytes ${opened?.content_base64?.length ?? 0}`,
        ].join("\n"),
    )
}

export async function removeAttachment(
    api: ActionApi,
    task: AttachmentTask,
    attachment: AttachmentMetadata,
): Promise<void> {
    if (!(await api.confirm("Remove attachment", `Remove ${attachment.display_name}?`))) return
    await api.call("remove_attachment", { id: task.id, attachment_id: attachment.id })
    api.toast(`${task.id} attachment removed`, "success")
}

function attachmentError(error: unknown): string {
    if (error instanceof Error) return error.message
    return String(error)
}

/** Run one attachment command and surface validation, size, or integrity errors. */
export async function runAttachmentSafely(
    api: ActionApi,
    action: string,
    work: () => Promise<void>,
    refresh?: () => Promise<void>,
): Promise<void> {
    try {
        await work()
        await refresh?.()
    } catch (error) {
        api.toast(`Attachment ${action} failed: ${attachmentError(error)}`, "error")
    }
}

export type AttachmentActions = {
    add(pick: AttachmentPick): Promise<void>
    open(attachment: AttachmentMetadata): Promise<void>
    remove(attachment: AttachmentMetadata): Promise<void>
}

/** Build the GUI/TUI detail command handlers from narrow injected ports. */
export function createAttachmentActions(options: {
    api: ActionApi
    task: () => AttachmentTask | null | undefined
    refresh?: () => Promise<void>
    reveal?: (attachment: AttachmentMetadata) => Promise<void> | void
}): AttachmentActions {
    const run = (action: string, work: (task: AttachmentTask) => Promise<void>) => {
        const task = options.task()
        if (!task) return Promise.resolve()
        return runAttachmentSafely(options.api, action, () => work(task), options.refresh)
    }
    return {
        add: (pick) => run("add", (task) => addAttachment(options.api, task, pick)),
        open: (attachment) => run("open", (task) => openAttachment(options.api, task, attachment, options.reveal)),
        remove: (attachment) => run("remove", (task) => removeAttachment(options.api, task, attachment)),
    }
}

/** Re-open the current detail after a command so attachment counts refresh. */
export function refreshDetailTask(
    state: () => { detail: AttachmentTask | null },
    refresh: () => Promise<void>,
    open: (task: { id: string }) => Promise<void>,
): () => Promise<void> {
    return async () => {
        const detail = state().detail
        if (detail) await open(detail)
        else await refresh()
    }
}

/** TUI handler for the per-row attachment controls. */
export function createTuiAttachmentHandler(options: {
    api: () => ActionApi
    state: () => { detail: AttachmentTask | null }
    pick: () => Promise<AttachmentPick | undefined>
    reveal: (attachment: AttachmentMetadata) => void | Promise<void>
    refresh: () => Promise<void>
}): (action: "add" | "open" | "remove", attachment?: AttachmentMetadata) => Promise<void> {
    return async (action, attachment) => {
        const detail = options.state().detail
        if (!detail) return
        const api = options.api()
        if (action === "add") {
            const pick = await options.pick()
            if (!pick) return
            await runAttachmentSafely(api, "add", () => addAttachment(api, detail, pick), options.refresh)
            return
        }
        if (!attachment) return
        if (action === "open") {
            await runAttachmentSafely(
                api,
                "open",
                () => openAttachment(api, detail, attachment, options.reveal),
                options.refresh,
            )
            return
        }
        await runAttachmentSafely(api, "remove", () => removeAttachment(api, detail, attachment), options.refresh)
    }
}

/** Resolve the absolute stored path for a GUI surface. */
export function revealStoredAttachment(
    root: string,
    attachment: AttachmentMetadata,
    reveal: (path: string) => Promise<void> | void,
): () => Promise<void> {
    return async () => {
        await reveal(attachmentPath(root, attachment.storage_path))
    }
}

export type SelectOption<T> = {
    title: string
    value: T
    description?: string
    disabled?: boolean
}

export type ActionApi = {
    root: string
    call(method: string, params?: Record<string, unknown>): Promise<unknown>
    alert(title: string, message: string): Promise<void>
    confirm(title: string, message: string, options?: { yes?: string; no?: string }): Promise<boolean | undefined>
    prompt(
        title: string,
        options?: { description?: string; placeholder?: string; value?: string },
    ): Promise<string | undefined>
    select<T>(title: string, options: readonly SelectOption<T>[], current?: T): Promise<T | undefined>
    toast(message: string, variant?: "info" | "success" | "warning" | "error"): void
}

export type TaskAction =
    | "show"
    | "claim"
    | "attach"
    | "checkpoint"
    | "handoff"
    | "submit"
    | "review"
    | "verify"
    | "finish"
    | "deliver"
    | "delivery"
    | "delivery_review"
    | "merge"
    | "refine"
    | "dep"
    | "block"
    | "unblock"
    | "cancel"
    | "retry"
    | "archive"
    | "restore"
    | "rules"

export type FleetSurface = "gui" | "tui"

export type FleetCommandGroup = "task" | "rules" | "maintenance" | "sync"

export type FleetCommand = {
    id: string
    title: string
    group: FleetCommandGroup
    description?: string
    args: readonly string[]
    surfaces: readonly FleetSurface[]
    taskAction?: TaskAction
}

export const TASK_ACTION_LABELS: Record<TaskAction, string> = {
    show: "Show detail",
    claim: "Claim task",
    attach: "Attach session",
    checkpoint: "Checkpoint",
    handoff: "Handoff",
    submit: "Submit for review",
    review: "Record review",
    verify: "Record verification",
    finish: "Finish",
    deliver: "Deliver PR/MR",
    delivery: "Refresh delivery",
    delivery_review: "Review delivery",
    merge: "Merge PR/MR",
    refine: "Refine",
    dep: "Add dependency",
    block: "Block",
    unblock: "Unblock",
    cancel: "Cancel",
    retry: "Retry",
    archive: "Archive",
    restore: "Restore",
    rules: "Rules for task",
}

const TASK_COMMAND_ARGS: Record<TaskAction, readonly string[]> = {
    show: ["id"],
    claim: ["id", "owner"],
    attach: ["id", "session"],
    checkpoint: ["id", "note", "next"],
    handoff: ["id", "note", "next"],
    submit: ["id", "summary", "evidence"],
    review: ["id", "family", "verdict", "summary", "findings"],
    verify: ["id", "status", "evidence"],
    finish: ["id", "summary", "degraded_review"],
    deliver: ["id"],
    delivery: ["id"],
    delivery_review: ["id", "verdict", "reviewer", "summary"],
    merge: ["id"],
    refine: ["id", "field", "value"],
    dep: ["id", "depends_on"],
    block: ["id", "reason"],
    unblock: ["id"],
    cancel: ["id", "reason"],
    retry: ["id"],
    archive: ["id", "reason"],
    restore: ["id"],
    rules: ["id", "touches"],
}

export const TASK_COMMANDS: readonly FleetCommand[] = (Object.keys(TASK_ACTION_LABELS) as TaskAction[]).map((id) => ({
    id,
    title: TASK_ACTION_LABELS[id],
    group: "task",
    args: TASK_COMMAND_ARGS[id],
    surfaces: ["gui", "tui"] as const,
    taskAction: id,
}))

export const FLEET_COMMANDS: readonly FleetCommand[] = [
    ...TASK_COMMANDS,
    {
        id: "rules",
        title: "Project rules",
        group: "rules",
        description: "List, add, update, archive, or review rules",
        args: [],
        surfaces: ["gui", "tui"],
    },
    {
        id: "maintenance",
        title: "Maintenance",
        group: "maintenance",
        description: "Rules review, postmortems, and board review",
        args: [],
        surfaces: ["gui", "tui"],
    },
    {
        id: "sync",
        title: "Board sync",
        group: "sync",
        description: "Plan, enable, run, inspect, or disable board sync",
        args: [],
        surfaces: ["gui", "tui"],
    },
]

export const SYNC_CONFIG_FIELDS = [
    "provider",
    "mode",
    "board",
    "mapping",
    "import_new",
    "export_new",
    "close_remote_on_done",
    "conflict_policy",
] as const

export const SYNC_MAPPING_KEYS = ["backlog", "ready", "doing", "review", "blocked", "done"] as const

export function commandsForSurface(surface: FleetSurface): FleetCommand[] {
    return FLEET_COMMANDS.filter((command) => command.surfaces.includes(surface))
}

export function taskCommandsForTask(task?: BoardTask): FleetCommand[] {
    if (!task) return []
    const available = new Set(availableTaskActions(task))
    return TASK_COMMANDS.filter((command) => command.taskAction && available.has(command.taskAction))
}

export async function chooseFleetCommand(
    api: ActionApi,
    task: BoardTask | undefined,
    surface: FleetSurface,
    refresh?: () => void | Promise<void>,
): Promise<void> {
    const commands = commandsForSurface(surface)
    const groups: FleetCommandGroup[] = ["task", "rules", "maintenance", "sync"].filter(
        (group): group is FleetCommandGroup => commands.some((command) => command.group === group),
    )
    if (groups.length === 0) return
    const group = await api.select(
        "Fleet action group",
        groups.map((value) => ({
            value,
            title:
                value === "rules"
                    ? "Project rules"
                    : value === "maintenance"
                      ? "Maintenance"
                      : value === "sync"
                        ? "Board sync"
                        : "Task actions",
        })),
        task ? "task" : "rules",
    )
    if (!group) return
    if (group === "rules") return rulesMenu(api, refresh)
    if (group === "maintenance") return maintenanceMenu(api, refresh)
    if (group === "sync") return syncMenu(api, refresh)
    if (!task) {
        await api.alert("Fleet actions", "Select a task first.")
        return
    }
    const action = await chooseTaskAction(api, task)
    if (action) await runTaskAction(api, task, action, refresh)
}

export function availableTaskActions(task?: BoardTask): TaskAction[] {
    if (!task) return []
    if (task.archived_at) return ["show", "restore", "rules"]

    const actions: TaskAction[] = ["show"]
    const terminal = task.status === "done" || task.status === "cancelled"
    if (!terminal) {
        if (task.status === "backlog" || task.status === "ready") actions.push("claim")
        if (task.status === "doing") actions.push("attach", "checkpoint", "handoff", "submit")
        if (task.status === "review") actions.push("review", "verify", "finish", "deliver")
        actions.push("refine", "dep")
        if (task.status !== "blocked") actions.push("block")
        if (task.status === "blocked") actions.push("unblock", "retry")
        actions.push("cancel")
    }
    if (task.delivery) actions.push("delivery", "delivery_review")
    if (task.delivery && !task.delivery.merged) actions.push("merge")
    if (terminal) actions.push("archive")
    actions.push("rules")
    return [...new Set(actions)]
}

export async function chooseTaskAction(api: ActionApi, task?: BoardTask): Promise<TaskAction | undefined> {
    if (!task) return undefined
    const actions = availableTaskActions(task)
    return api.select(
        `${task.id} · ${task.title}`,
        actions.map((value) => ({
            value,
            title: TASK_ACTION_LABELS[value],
            description: value === "show" ? "Open task detail" : undefined,
        })),
        actions[0],
    )
}

function valueOrAbort(value: string | undefined): string | null {
    if (value === undefined) return null
    return value.trim()
}

function editableValue(value: unknown): string {
    if (typeof value === "string") return value
    if (typeof value === "number" || typeof value === "boolean") return String(value)
    return ""
}

export async function runTaskAction(
    api: ActionApi,
    task: BoardTask,
    action: TaskAction,
    refresh?: () => void | Promise<void>,
): Promise<void> {
    const id = task.id
    const call = (method: string, params: Record<string, unknown> = {}) => api.call(method, { id, ...params })
    try {
        switch (action) {
            case "show":
                return
            case "claim": {
                const owner = valueOrAbort(await api.prompt("Claim owner", { value: "tui" }))
                if (owner === null) return
                await call("claim", { owner })
                api.toast(`${id} claimed`, "success")
                break
            }
            case "attach": {
                const session = valueOrAbort(await api.prompt("Session id to attach"))
                if (session === null || !session) return
                await call("attach", { session })
                api.toast(`${id} attached`, "success")
                break
            }
            case "checkpoint": {
                const note = valueOrAbort(await api.prompt("Checkpoint note"))
                if (note === null || !note) return
                const next = valueOrAbort(await api.prompt("Next step", { value: "" }))
                if (next === null) return
                await call("checkpoint", { note, next })
                api.toast(`${id} checkpointed`, "success")
                break
            }
            case "handoff": {
                const note = valueOrAbort(await api.prompt("Handoff note"))
                if (note === null || !note) return
                const next = valueOrAbort(await api.prompt("Next step"))
                if (next === null || !next) return
                await call("handoff", { note, next })
                api.toast(`${id} handed off`, "success")
                break
            }
            case "submit": {
                const summary = valueOrAbort(await api.prompt("Submit summary", { value: "" }))
                if (summary === null) return
                const evidence = valueOrAbort(await api.prompt("Evidence", { value: "" }))
                if (evidence === null) return
                await call("submit", { summary, evidence })
                api.toast(`${id} submitted`, "success")
                break
            }
            case "review": {
                const family = await api.select(
                    "Review role",
                    [
                        { value: "fallback", title: "Fallback" },
                        { value: "secondary", title: "Secondary" },
                        { value: "primary", title: "Primary" },
                    ],
                    "fallback",
                )
                if (!family) return
                const verdict = await api.select(
                    "Verdict",
                    [
                        { value: "APPROVE", title: "Approve" },
                        { value: "APPROVE_WITH_NOTES", title: "Approve with notes" },
                        { value: "BLOCK", title: "Block" },
                    ],
                    "APPROVE",
                )
                if (!verdict) return
                const summary = valueOrAbort(await api.prompt("Review summary", { value: "" }))
                if (summary === null) return
                const findings = valueOrAbort(await api.prompt("Findings (file:line)", { value: "" }))
                if (findings === null) return
                await call("review", { family, verdict, summary, findings })
                api.toast(`${id} review recorded`, "success")
                break
            }
            case "verify": {
                const status = await api.select(
                    "Verification",
                    [
                        { value: "PASS", title: "PASS" },
                        { value: "FAIL", title: "FAIL" },
                    ],
                    "PASS",
                )
                if (!status) return
                const evidence = valueOrAbort(await api.prompt("Verification evidence", { value: "" }))
                if (evidence === null) return
                await call("verify", { status, evidence })
                api.toast(`${id} verification recorded`, "success")
                break
            }
            case "finish": {
                if (!(await api.confirm("Finish task", `Finish ${id} now?`))) return
                const summary = valueOrAbort(await api.prompt("Finish summary", { value: "" }))
                if (summary === null) return
                const degraded = valueOrAbort(await api.prompt("Degraded review reason (optional)", { value: "" }))
                if (degraded === null) return
                await call("finish", {
                    summary,
                    ...(degraded ? { degraded_review: degraded } : {}),
                })
                api.toast(`${id} finished`, "success")
                break
            }
            case "deliver": {
                if (!(await api.confirm("Deliver", `Push ${id} and create/reuse its PR/MR?`))) return
                await call("deliver")
                api.toast(`${id} delivery started`, "success")
                break
            }
            case "delivery": {
                const result = (await call("delivery")) as {
                    url?: string
                    pull_request_number?: number
                    checks_state?: string
                }
                api.toast(
                    `Delivery ${result.pull_request_number ? `#${result.pull_request_number}` : ""} ${result.checks_state ?? "refreshed"}`,
                    "info",
                )
                break
            }
            case "delivery_review": {
                const verdict = await api.select(
                    "Delivery review",
                    [
                        { value: "APPROVE", title: "Approve" },
                        { value: "APPROVE_WITH_NOTES", title: "Approve with notes" },
                        { value: "BLOCK", title: "Block" },
                    ],
                    "APPROVE",
                )
                if (!verdict) return
                const reviewer = valueOrAbort(await api.prompt("Reviewer", { value: "tui" }))
                if (reviewer === null || !reviewer) return
                const summary = valueOrAbort(await api.prompt("Summary", { value: "" }))
                if (summary === null) return
                await call("delivery_review", { verdict, reviewer, summary })
                api.toast(`${id} delivery review recorded`, "success")
                break
            }
            case "merge": {
                if (!(await api.confirm("Merge delivery", `Merge the PR/MR for ${id}?`))) return
                await call("merge_pr")
                api.toast(`${id} merge requested`, "success")
                break
            }
            case "refine": {
                const field = await api.select(
                    "Refine field",
                    [
                        { value: "title", title: "Title", description: task.title },
                        { value: "body", title: "Body", description: "Markdown" },
                        { value: "acceptance", title: "Acceptance", description: task.acceptance },
                        {
                            value: "touches",
                            title: "Touches",
                            description: task.touches.join(", "),
                        },
                        { value: "size", title: "Size", description: task.size },
                        { value: "risk", title: "Risk", description: task.risk },
                        {
                            value: "priority",
                            title: "Priority",
                            description: String(task.priority),
                        },
                        {
                            value: "review_count",
                            title: "Review count",
                            description: String(task.review_count),
                        },
                        {
                            value: "verify_required",
                            title: "Verify required",
                            description: String(task.verify_required),
                        },
                    ],
                    "priority",
                )
                if (!field) return
                const params: Record<string, unknown> = { ready: false }
                if (field === "size") {
                    const size = await api.select(
                        "Size",
                        ["XS", "S", "M", "L"].map((value) => ({ value, title: value })),
                        task.size,
                    )
                    if (!size) return
                    params.size = size
                } else if (field === "risk") {
                    const risk = await api.select(
                        "Risk",
                        ["low", "standard", "risky"].map((value) => ({ value, title: value })),
                        task.risk,
                    )
                    if (!risk) return
                    params.risk = risk
                } else if (field === "verify_required") {
                    params.verify_required = !task.verify_required
                } else if (field === "touches") {
                    const value = valueOrAbort(
                        await api.prompt("Touches (comma separated)", {
                            value: task.touches.join(", "),
                        }),
                    )
                    if (value === null) return
                    params.touches = value
                        .split(",")
                        .map((item) => item.trim())
                        .filter(Boolean)
                } else {
                    const value = valueOrAbort(
                        await api.prompt(field, {
                            value: editableValue((task as unknown as Record<string, unknown>)[field]),
                        }),
                    )
                    if (value === null) return
                    if (field === "priority" || field === "review_count") {
                        const number = Number.parseInt(value, 10)
                        if (!Number.isFinite(number)) return
                        params[field] = number
                    } else {
                        params[field] = value
                    }
                }
                await call("refine", params)
                api.toast(`${id} refined`, "success")
                break
            }
            case "dep": {
                const dependsOn = valueOrAbort(await api.prompt("Depends on task id"))
                if (dependsOn === null || !dependsOn) return
                await call("dep", { depends_on: [dependsOn] })
                api.toast(`${id} dependency added`, "success")
                break
            }
            case "block": {
                const reason = valueOrAbort(await api.prompt("Block reason"))
                if (reason === null || !reason) return
                if (!(await api.confirm("Block task", `Block ${id}?\n\n${reason}`))) return
                await call("block", { reason })
                api.toast(`${id} blocked`, "warning")
                break
            }
            case "unblock": {
                if (!(await api.confirm("Unblock task", `Return ${id} to the board?`))) return
                await call("unblock")
                api.toast(`${id} unblocked`, "success")
                break
            }
            case "cancel": {
                const reason = valueOrAbort(await api.prompt("Cancel reason"))
                if (reason === null || !reason) return
                if (!(await api.confirm("Cancel task", `Cancel ${id}?\n\n${reason}`))) return
                await call("cancel", { reason })
                api.toast(`${id} cancelled`, "warning")
                break
            }
            case "retry": {
                if (!(await api.confirm("Retry task", `Retry ${id}?`))) return
                await call("retry")
                api.toast(`${id} retried`, "success")
                break
            }
            case "archive": {
                const reason = valueOrAbort(await api.prompt("Archive reason", { value: "archived from TUI" }))
                if (reason === null || !reason) return
                if (!(await api.confirm("Archive task", `Archive ${id}?`))) return
                await call("archive", { reason })
                api.toast(`${id} archived`, "success")
                break
            }
            case "restore": {
                if (!(await api.confirm("Restore task", `Restore ${id} to the board?`))) return
                await call("restore")
                api.toast(`${id} restored`, "success")
                break
            }
            case "rules": {
                const data = (await api.call("rules", {
                    touches: task.touches,
                    include_inactive: true,
                })) as RulesResponse
                await api.alert(`Rules for ${id}`, data.markdown || `${data.count} rules`)
                break
            }
        }
        await refresh?.()
    } catch (error) {
        api.toast(
            `${TASK_ACTION_LABELS[action]} failed: ${error instanceof Error ? error.message : String(error)}`,
            "error",
        )
    }
}

type RulesResponse = { count: number; rules: ProjectRule[]; markdown: string }
type PostmortemsResponse = { count: number; postmortems: Postmortem[]; markdown: string }

export async function rulesMenu(api: ActionApi, refresh?: () => void | Promise<void>): Promise<void> {
    try {
        const action = await api.select(
            "Project rules",
            [
                { value: "list", title: "List rules" },
                { value: "add", title: "Add rule" },
                { value: "update", title: "Update rule" },
                { value: "archive", title: "Archive rule" },
                { value: "review", title: "Rules review status / create" },
            ],
            "list",
        )
        if (!action) return
        if (action === "list") {
            const data = (await api.call("rules", { include_inactive: true })) as RulesResponse
            await api.alert("Project rules", data.markdown || `${data.count} rules`)
            return
        }
        if (action === "add") {
            const title = valueOrAbort(await api.prompt("Rule title"))
            if (title === null || !title) return
            const text = valueOrAbort(await api.prompt("Rule text (must/never)"))
            if (text === null || !text) return
            const kind = await api.select(
                "Rule kind",
                [
                    { value: "requirement", title: "Requirement" },
                    { value: "forbidden", title: "Forbidden" },
                    { value: "convention", title: "Convention" },
                ],
                "requirement",
            )
            if (!kind) return
            const severity = await api.select(
                "Severity",
                [
                    { value: "must", title: "Must" },
                    { value: "should", title: "Should" },
                ],
                "must",
            )
            if (!severity) return
            await api.call("rule_add", { title, text, kind, severity })
            api.toast("Rule added", "success")
            await refresh?.()
            return
        }
        const data = (await api.call("rules", { include_inactive: true })) as RulesResponse
        if (action === "review") {
            const status = (await api.call("rules_review_status")) as {
                due: boolean
                task_id?: string
            }
            if (!status.due) {
                await api.alert("Rules review", "Not due")
                return
            }
            if (
                !(await api.confirm(
                    "Rules review",
                    `A rules review is due${status.task_id ? ` (${status.task_id})` : ""}. Create or reuse its task?`,
                ))
            )
                return
            const created = (await api.call("rules_review")) as {
                task_id?: string
                created: boolean
            }
            api.toast(
                created.created
                    ? `Review task ${created.task_id} created`
                    : `Review task ${created.task_id} already open`,
                "info",
            )
            await refresh?.()
            return
        }
        const rule = await api.select(
            "Select rule",
            data.rules.map((item) => ({
                value: item.id,
                title: `${item.id} · ${item.title}`,
                description: `${item.severity}/${item.enforcement}`,
            })),
        )
        if (!rule) return
        if (action === "archive") {
            if (!(await api.confirm("Archive rule", `Archive ${rule}?`))) return
            await api.call("rule_archive", { id: rule })
            api.toast(`${rule} archived`, "success")
        } else {
            const title = valueOrAbort(
                await api.prompt("Rule title", {
                    value: data.rules.find((item) => item.id === rule)?.title,
                }),
            )
            if (title === null || !title) return
            const text = valueOrAbort(
                await api.prompt("Rule text", {
                    value: data.rules.find((item) => item.id === rule)?.text,
                }),
            )
            if (text === null || !text) return
            await api.call("rule_update", { id: rule, title, text })
            api.toast(`${rule} updated`, "success")
        }
        await refresh?.()
    } catch (error) {
        api.toast(`Rules action failed: ${error instanceof Error ? error.message : String(error)}`, "error")
    }
}

export async function maintenanceMenu(api: ActionApi, refresh?: () => void | Promise<void>): Promise<void> {
    try {
        const action = await api.select("Maintenance", [
            { value: "rules", title: "Rules", description: "List, add, update, archive" },
            {
                value: "rules_review",
                title: "Rules review",
                description: "Status / create review task",
            },
            { value: "rules_complete", title: "Complete rules review" },
            {
                value: "postmortems",
                title: "Postmortems",
                description: "List, show, add, update, close",
            },
            {
                value: "board_review",
                title: "Board review",
                description: "Status / create review task",
            },
            { value: "board_complete", title: "Complete board review" },
        ])
        if (!action) return
        if (action === "rules") return rulesMenu(api, refresh)
        if (action === "rules_review") {
            const status = (await api.call("rules_review_status")) as {
                due: boolean
                task_id?: string
            }
            if (!status.due) {
                await api.alert("Rules review", "Not due")
                return
            }
            if (
                !(await api.confirm(
                    "Rules review",
                    `A rules review is due${status.task_id ? ` (${status.task_id})` : ""}. Create or reuse its task?`,
                ))
            )
                return
            const created = (await api.call("rules_review")) as {
                task_id?: string
                created: boolean
            }
            api.toast(
                created.created
                    ? `Review task ${created.task_id} created`
                    : `Review task ${created.task_id} already open`,
                "info",
            )
        } else if (action === "rules_complete") {
            if (!(await api.confirm("Complete rules review", "Mark the current rules review complete?"))) return
            await api.call("rules_review_complete")
            api.toast("Rules review completed", "success")
        } else if (action === "postmortems") {
            const data = (await api.call("postmortems", {
                include_closed: true,
            })) as PostmortemsResponse
            const choice = await api.select(
                "Postmortems",
                [
                    { value: "list", title: "List postmortems" },
                    { value: "show", title: "Show postmortem" },
                    { value: "add", title: "Add postmortem" },
                    { value: "update", title: "Update postmortem" },
                    { value: "close", title: "Close postmortem" },
                ],
                "list",
            )
            if (!choice) return
            if (choice === "list") {
                await api.alert("Postmortems", data.markdown || `${data.count} postmortems`)
                return
            }
            if (choice === "add") {
                const title = valueOrAbort(await api.prompt("Postmortem title"))
                if (title === null || !title) return
                const rootCause = valueOrAbort(await api.prompt("Root cause"))
                if (rootCause === null || !rootCause) return
                const resolution = valueOrAbort(await api.prompt("Resolution"))
                if (resolution === null || !resolution) return
                await api.call("postmortem_add", { title, root_cause: rootCause, resolution })
                api.toast("Postmortem opened", "success")
            } else {
                const item = await api.select(
                    "Select postmortem",
                    data.postmortems
                        .filter((pm) => (choice === "close" ? pm.status !== "closed" : true))
                        .map((pm) => ({
                            value: pm.id,
                            title: `${pm.id} · ${pm.title}`,
                            description: `${pm.status} · ${pm.severity}`,
                        })),
                )
                if (!item) return
                if (choice === "show") {
                    const pm = (await api.call("postmortem_show", { id: item })) as Postmortem
                    await api.alert(
                        `${pm.id} · ${pm.title}`,
                        [
                            `status ${pm.status} · severity ${pm.severity}`,
                            `impact: ${pm.impact || "—"}`,
                            `root cause: ${pm.root_cause}`,
                            `detection: ${pm.detection || "—"}`,
                            `resolution: ${pm.resolution}`,
                            `prevention: ${pm.prevention || "—"}`,
                            `rules: ${pm.rule_ids.join(", ") || "—"}`,
                            `gates: ${pm.gate_task_ids.join(", ") || "—"}`,
                        ].join("\n"),
                    )
                    return
                }
                if (choice === "close") {
                    if (!(await api.confirm("Close postmortem", `Close ${item}?`))) return
                    await api.call("postmortem_close", { id: item })
                    api.toast(`${item} closed`, "success")
                } else {
                    const existing = data.postmortems.find((pm) => pm.id === item)
                    const title = valueOrAbort(await api.prompt("Title", { value: existing?.title }))
                    if (title === null || !title) return
                    const summary = valueOrAbort(await api.prompt("Summary", { value: existing?.summary }))
                    if (summary === null) return
                    const status = await api.select(
                        "Status",
                        [
                            { value: "open", title: "Open" },
                            { value: "monitoring", title: "Monitoring" },
                            { value: "closed", title: "Closed" },
                        ],
                        existing?.status === "closed"
                            ? "closed"
                            : existing?.status === "monitoring"
                              ? "monitoring"
                              : "open",
                    )
                    if (!status) return
                    const rootCause = valueOrAbort(await api.prompt("Root cause", { value: existing?.root_cause }))
                    if (rootCause === null || !rootCause) return
                    const resolution = valueOrAbort(await api.prompt("Resolution", { value: existing?.resolution }))
                    if (resolution === null || !resolution) return
                    const prevention = valueOrAbort(await api.prompt("Prevention", { value: existing?.prevention }))
                    if (prevention === null) return
                    await api.call("postmortem_update", {
                        id: item,
                        title,
                        summary,
                        status,
                        root_cause: rootCause,
                        resolution,
                        prevention,
                    })
                    api.toast(`${item} updated`, "success")
                }
            }
        } else if (action === "board_review") {
            const status = (await api.call("board_review_status")) as {
                due: boolean
                task_id?: string
            }
            if (!status.due) {
                await api.alert("Board review", "Not due")
                return
            }
            if (
                !(await api.confirm(
                    "Board review",
                    `A board review is due${status.task_id ? ` (${status.task_id})` : ""}. Create or reuse its task?`,
                ))
            )
                return
            const created = (await api.call("board_review")) as {
                task_id?: string
                created: boolean
            }
            api.toast(
                created.created
                    ? `Review task ${created.task_id} created`
                    : `Review task ${created.task_id} already open`,
                "info",
            )
        } else if (action === "board_complete") {
            if (!(await api.confirm("Complete board review", "Mark the current board review complete?"))) return
            await api.call("board_review_complete")
            api.toast("Board review completed", "success")
        }
        await refresh?.()
    } catch (error) {
        api.toast(`Maintenance action failed: ${error instanceof Error ? error.message : String(error)}`, "error")
    }
}

type SyncDraft = {
    provider: "github" | "gitlab"
    mode: "import" | "export" | "bidirectional"
    owner: string
    repo: string
    number: string
    name: string
    importNew: boolean
    exportNew: boolean
    closeRemoteOnDone: boolean
    conflictPolicy: "skip" | "block"
    mapping: Record<string, string>
}

const syncDrafts = new Map<string, SyncDraft>()

const DEFAULT_MAPPING: Record<string, string> = {
    backlog: "Todo",
    ready: "Todo",
    doing: "In Progress",
    review: "In Review",
    blocked: "Blocked",
    done: "Done",
}

function normalizeMapping(mapping: Record<string, string | null | undefined> | undefined): Record<string, string> {
    const normalized: Record<string, string> = { ...DEFAULT_MAPPING }
    for (const [key, value] of Object.entries(mapping ?? {})) {
        if (value === null || value === undefined) continue
        normalized[key] = value
    }
    return normalized
}

function syncDraft(api: ActionApi, status: SyncStatus): SyncDraft {
    const stored = syncDrafts.get(api.root)
    if (stored) return stored
    const config = status.config
    return {
        provider: config.provider === "gitlab" ? "gitlab" : "github",
        mode:
            config.mode === "import" || config.mode === "export" || config.mode === "bidirectional"
                ? config.mode
                : "bidirectional",
        owner: config.board.owner ?? "",
        repo: config.board.repo ?? "",
        number: config.board.number === undefined ? "" : String(config.board.number),
        name: config.board.name ?? "",
        importNew: config.import_new ?? true,
        exportNew: config.export_new ?? false,
        closeRemoteOnDone: config.close_remote_on_done ?? false,
        conflictPolicy: config.conflict_policy === "block" ? "block" : "skip",
        mapping: normalizeMapping(config.mapping),
    }
}

async function collectSyncConfig(
    api: ActionApi,
    status: SyncStatus,
): Promise<
    | {
          config: Record<string, unknown>
          summary: string
      }
    | undefined
> {
    const current = syncDraft(api, status)
    const provider = await api.select(
        "Provider",
        [
            { value: "github", title: "GitHub" },
            { value: "gitlab", title: "GitLab" },
        ],
        current.provider,
    )
    if (!provider) return
    const mode = await api.select(
        "Sync mode",
        [
            { value: "bidirectional", title: "Bidirectional" },
            { value: "import", title: "Pull/import only" },
            { value: "export", title: "Push/export only" },
        ],
        current.mode,
    )
    if (!mode) return
    const owner = valueOrAbort(await api.prompt("Board owner/group", { value: current.owner }))
    if (owner === null) return
    const repo = valueOrAbort(await api.prompt("Repository (optional full project path)", { value: current.repo }))
    if (repo === null) return
    const numberText = valueOrAbort(await api.prompt("Project/board number (optional)", { value: current.number }))
    if (numberText === null) return
    const name = valueOrAbort(await api.prompt("Board name (optional)", { value: current.name }))
    if (name === null) return
    const importNew = await api.select(
        "Import new remote issues",
        [
            { value: true, title: "Yes" },
            { value: false, title: "No" },
        ],
        current.importNew,
    )
    if (importNew === undefined) return
    const exportNew = await api.select(
        "Export new local tasks",
        [
            { value: false, title: "No" },
            { value: true, title: "Yes, create remote items" },
        ],
        current.exportNew,
    )
    if (exportNew === undefined) return
    const closeRemoteOnDone = await api.select(
        "Close remote items when Fleet is Done",
        [
            { value: false, title: "Never (safe)" },
            { value: true, title: "Requested (not applied; never closes)" },
        ],
        current.closeRemoteOnDone,
    )
    if (closeRemoteOnDone === undefined) return
    const conflictPolicy = await api.select(
        "Conflict policy",
        [
            { value: "skip", title: "Skip and mark conflict" },
            { value: "block", title: "Block the Fleet task" },
        ],
        current.conflictPolicy,
    )
    if (!conflictPolicy) return
    const mapping: Record<string, string> = {}
    for (const key of SYNC_MAPPING_KEYS) {
        const value = valueOrAbort(
            await api.prompt(`Mapping: ${key}`, {
                description: "Board column or issue label",
                value: current.mapping[key],
            }),
        )
        if (value === null) return
        mapping[key] = value
    }
    const number = numberText.length > 0 ? Number.parseInt(numberText, 10) : undefined
    if (number !== undefined && !Number.isFinite(number)) {
        api.toast("Board number must be numeric", "error")
        return
    }
    const board = {
        owner,
        ...(repo ? { repo } : {}),
        ...(number !== undefined ? { number } : {}),
        ...(name ? { name } : {}),
    }
    const next: SyncDraft = {
        provider: provider as SyncDraft["provider"],
        mode: mode as SyncDraft["mode"],
        owner,
        repo,
        number: numberText,
        name,
        importNew,
        exportNew,
        closeRemoteOnDone,
        conflictPolicy: conflictPolicy as "skip" | "block",
        mapping,
    }
    syncDrafts.set(api.root, next)
    const config = {
        provider,
        mode,
        board,
        mapping,
        import_new: importNew,
        export_new: exportNew,
        close_remote_on_done: closeRemoteOnDone,
        conflict_policy: conflictPolicy,
    }
    const summary = [
        `${provider}/${mode}`,
        `board ${owner || "—"}${repo ? `/${repo}` : ""}${number !== undefined ? `#${number}` : ""}${name ? ` (${name})` : ""}`,
        `import_new=${importNew} export_new=${exportNew} close_remote_on_done=${closeRemoteOnDone} conflict_policy=${conflictPolicy}`,
        `mapping ${SYNC_MAPPING_KEYS.map((key) => `${key}=${mapping[key]}`).join(", ")}`,
    ].join("\n")
    return { config, summary }
}

export async function syncMenu(
    api: ActionApi,
    refresh?: () => void | Promise<void>,
    initial?: "status" | "plan" | "enable" | "now" | "disable",
): Promise<void> {
    try {
        const status = (await api.call("sync_status")) as SyncStatus
        const action =
            initial ??
            (await api.select(
                "Board sync",
                [
                    {
                        value: "status",
                        title: "Status",
                        description: status.config_exists
                            ? `${status.link_count} links · ${status.state.conflicts} conflicts`
                            : "not configured",
                    },
                    { value: "plan", title: "Plan", description: "Dry run; never writes" },
                    {
                        value: "enable",
                        title: "Enable",
                        description: status.config.enabled ? "already enabled" : "requires confirmation",
                    },
                    { value: "now", title: "Sync now", description: "pull, compare, push" },
                    { value: "disable", title: "Disable", description: "leave remote untouched" },
                ],
                "status",
            ))
        if (!action) return
        if (action === "status") {
            await api.alert(
                "Board sync",
                [
                    `config: ${status.config_exists ? `${status.config.provider}/${status.config.mode} enabled=${status.config.enabled}` : "missing"}`,
                    `board: ${status.config.board.owner ?? "—"}${status.config.board.repo ? `/${status.config.board.repo}` : ""}${status.config.board.number ? `#${status.config.board.number}` : ""}`,
                    `flags: import_new=${status.config.import_new} export_new=${status.config.export_new} close_remote_on_done=${status.config.close_remote_on_done} conflict_policy=${status.config.conflict_policy}`,
                    `mapping: ${
                        Object.entries(status.config.mapping ?? {})
                            .map(([key, value]) => `${key}=${value}`)
                            .join(", ") || "—"
                    }`,
                    `links: ${status.link_count} ${JSON.stringify(status.by_status)}`,
                    `last: ${status.state.last_run_at ?? "never"} · ${status.state.last_result ?? "—"}`,
                    `conflicts: ${status.state.conflicts}`,
                ].join("\n"),
            )
            return
        }
        if (action === "disable") {
            if (!(await api.confirm("Disable sync", "Stop future board sync? Remote items are left untouched."))) return
            await api.call("sync_disable")
            api.toast("Board sync disabled", "success")
            await refresh?.()
            return
        }
        if (action === "now") {
            const dryRun = await api.select(
                "Sync mode",
                [
                    { value: false, title: "Apply safe actions" },
                    { value: true, title: "Dry run" },
                ],
                false,
            )
            if (dryRun === undefined) return
            if (
                !dryRun &&
                !(await api.confirm("Sync now", "Apply imports, export_new creates, and mapped-field pushes?"))
            )
                return
            const result = (await api.call("sync_now", { dry_run: dryRun })) as {
                imported: number
                pushed: number
                pulled: number
                conflicts: number
            }
            api.toast(
                `sync: +${result.imported} pull ${result.pulled} push ${result.pushed} conflicts ${result.conflicts}`,
                result.conflicts > 0 ? "warning" : "success",
            )
            await refresh?.()
            return
        }

        const collected = await collectSyncConfig(api, status)
        if (!collected) return
        const plan = (await api.call("sync_plan", collected.config)) as SyncPlan
        const summary = [
            collected.summary,
            `board: ${plan.board.exists ? (plan.board.name ?? plan.board.url ?? "found") : "missing"}${plan.board.error ? ` (${plan.board.error})` : ""}`,
            `remote: ${plan.remote_count} · linked: ${plan.linked_count}`,
            `actions: ${plan.actions.map((item) => `${item.action}${item.task_id ? ` ${item.task_id}` : ""}${item.remote_id ? ` ${item.remote_id}` : ""}`).join(", ") || "none"}`,
            plan.warnings.length > 0
                ? `warnings:\n${plan.warnings.map((item) => `- ${item}`).join("\n")}`
                : "warnings: none",
        ].join("\n")
        if (action === "plan") {
            await api.alert("Sync plan", summary)
            return
        }
        if (!plan.board.exists) {
            await api.alert("Sync plan", `${summary}\n\nThe board is missing; sync was not enabled.`)
            return
        }
        if (!(await api.confirm("Enable sync", `${summary}\n\nEnable this configuration?`))) return
        await api.call("sync_enable", { ...collected.config, confirmed: true })
        api.toast("Board sync enabled", "success")
        await refresh?.()
    } catch (error) {
        api.toast(`Sync action failed: ${error instanceof Error ? error.message : String(error)}`, "error")
    }
}

export function syncStatusLine(status?: SyncStatus): string {
    if (!status) return "sync —"
    if (!status.config_exists) return "sync not configured"
    return `sync ${status.config.provider}/${status.config.mode} ${status.config.enabled ? "on" : "off"} · ${status.link_count} links · ${status.state.conflicts} conflicts`
}

export function quotaLine(quota?: {
    degraded: boolean
    reason?: string
    selected?: Array<{ family: string; model: string }>
}): string {
    if (!quota) return "quota —"
    if (quota.selected && quota.selected.length > 0) {
        return `quota ${quota.selected.map((item) => item.family).join("+")}${quota.degraded ? " degraded" : ""}`
    }
    return `quota ${quota.degraded ? "degraded" : "healthy"}${quota.reason ? ` · ${quota.reason}` : ""}`
}

export function reviewRateLine(rate: number): string {
    return `review blocks ${Math.round(rate * 100)}%`
}
