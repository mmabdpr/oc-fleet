/* global module */

// Engine "no board here" answers, matched exactly so an unrelated failure
// (for example a missing backup file) is never hidden behind the empty state.
const MISSING_BOARD = /^fleet is not initialized at |^no fleet board (under|at|found from) /i
const REQUIRED_PORTS = [
    "onChange",
    "bridge",
    "dialogs",
    "notify",
    "tabs",
    "view",
    "taskDialog",
    "surface",
    "shellFactory",
    "model",
]
const PLACEHOLDER = "—"
const CANCELLED = { cancelled: true }
const SYNC_MAPPING_KEYS = ["backlog", "ready", "doing", "review", "blocked", "done"]
const EFFORT_ROLES = ["primary", "secondary", "fallback", "architect"]
const OTHER_MODEL = "__other__"
const DEFAULT_SYNC_MAPPING = {
    backlog: "Todo",
    ready: "Todo",
    doing: "In Progress",
    review: "In Review",
    blocked: "Blocked",
    done: "Done",
}

function orDash(value) {
    return value ? value : PLACEHOLDER
}

function joinDash(values) {
    return values && values.length ? values.join(", ") : PLACEHOLDER
}

function defaultTo(value, fallback) {
    return value === undefined || value === null ? fallback : value
}

function createBoardController(ports) {
    if (!ports || REQUIRED_PORTS.some((name) => !ports[name])) {
        throw new TypeError(
            "fleet board requires bridge, dialogs, notify, tabs, view, taskDialog, surface, shellFactory, model, and onChange ports",
        )
    }

    const {
        BOARD_COLUMNS,
        EMPTY_DETAIL,
        EMPTY_GLOSSARY,
        EMPTY_RULES,
        TASK_ACTION_LABELS,
        applyColumnSort,
        availableTaskActions,
        columnSort,
        orchestratorId,
        flipColumnSort,
        initialBoardState,
        loopRestartToast,
        message,
        preferredView,
        sortChoiceOptions,
        sortDialogTitle,
        toggledView,
        toggleSortSync,
        withBoardTagInput,
        withColumnTagInput,
    } = ports.model

    let board = initialBoardState()
    let version = 0
    let refreshSeq = 0
    let loadSeq = 0
    let detailSeq = 0
    let refreshInFlight = false
    let restarting = false
    const syncDrafts = new Map()

    const shell = ports.shellFactory({
        bridge: ports.bridge,
        onChange: () => {
            publish()
        },
    })

    function snapshot() {
        const shellState = shell.state()
        return {
            ...board,
            phase: shellState.phase,
            directory: shellState.directory,
            initialized: shellState.initialized,
            loop: board.loop || shellState.loop,
            busy: shellState.busy,
            notice: shellState.notice,
            error: board.error || shellState.error,
            loadingStage: "",
            version,
        }
    }

    function publish() {
        version += 1
        const next = snapshot()
        ports.onChange(next)
        return next
    }

    function requireRoot() {
        const root = shell.state().directory
        if (!root) {
            ports.notify("no workspace folder is available", "error")
            return ""
        }
        return root
    }

    function clearReadModel(patch = {}) {
        const error = patch.error || ""
        board = {
            ...board,
            tasks: [],
            status: null,
            loop: null,
            loaded: false,
            fleetMissing: false,
            detail: { ...EMPTY_DETAIL, history: [] },
            rules: { ...EMPTY_RULES, rules: [] },
            glossary: { ...EMPTY_GLOSSARY, terms: [] },
            error: "",
            notice: "",
            ...patch,
            refreshing: error ? false : Boolean(patch.refreshing),
        }
    }

    async function promptText(title, initial) {
        const value = await ports.dialogs.prompt(initial === undefined ? { title } : { title, initial })
        if (typeof value !== "string") throw CANCELLED
        return value.trim()
    }

    async function promptRequired(title, initial) {
        const value = await promptText(title, initial)
        if (!value) throw CANCELLED
        return value
    }

    async function selectRequired(title, options, value) {
        const picked = await ports.dialogs.select(value === undefined ? { title, options } : { title, options, value })
        if (typeof picked !== "string") throw CANCELLED
        return picked
    }

    async function confirmRequired(title, body) {
        const confirmed = await ports.dialogs.confirm({ title, body })
        if (confirmed !== true) throw CANCELLED
        return true
    }

    function ruleList(result) {
        return result && Array.isArray(result.rules) ? result.rules : []
    }

    function editableValue(value) {
        return value === undefined ? "" : String(value)
    }

    async function fetchRules(root, includeInactive) {
        const response = await ports.bridge.query.call(root, "rules", { include_inactive: includeInactive })
        return response.result || {}
    }

    async function loadBoard(root, ticket) {
        const seq = ++loadSeq
        const stale = () =>
            seq !== loadSeq || (ticket !== undefined && ticket !== refreshSeq) || shell.state().directory !== root
        try {
            const [tasksResponse, statusResponse, loop] = await Promise.all([
                ports.bridge.query.call(root, "board_tasks", {}),
                ports.bridge.query.call(root, "status", {}),
                ports.bridge.query.loop(root),
            ])
            if (stale()) return snapshot()
            const tasks = Array.isArray(tasksResponse.result) ? tasksResponse.result : []
            board = {
                ...board,
                tasks,
                status: statusResponse.result || null,
                loop,
                loaded: true,
                refreshing: false,
                fleetMissing: false,
                error: "",
            }
            if (board.glossary.open) await refreshGlossary()
        } catch (error) {
            if (stale()) return snapshot()
            if (MISSING_BOARD.test(message(error))) {
                clearReadModel({ fleetMissing: true })
            } else {
                clearReadModel({ error: message(error) })
            }
        }
        publish()
        return snapshot()
    }

    async function refresh(directory) {
        const ticket = ++refreshSeq
        refreshInFlight = true
        try {
            const normalized = typeof directory === "string" ? directory.trim() : ""
            if (normalized !== shell.state().directory) clearReadModel({ refreshing: true })
            else board = { ...board, refreshing: true, error: "", notice: "", fleetMissing: false }
            publish()
            const shellState = await shell.refresh(directory)
            if (ticket !== refreshSeq) return snapshot()
            if (shellState.phase !== "ready") {
                clearReadModel()
                publish()
                return snapshot()
            }
            if (!shellState.initialized) {
                clearReadModel({ fleetMissing: true })
                publish()
                return snapshot()
            }
            return await loadBoard(shellState.directory, ticket)
        } finally {
            if (ticket === refreshSeq) refreshInFlight = false
        }
    }

    async function backgroundRefresh() {
        if (refreshInFlight) return snapshot()
        const shellState = shell.state()
        if (!shellState.directory || shellState.busy || shellState.phase !== "ready" || !board.loaded) {
            return snapshot()
        }
        // Background polling is a read-only reload: it must never run the
        // ensure command or touch the command/write port, so a refresh can
        // never start the engine or append loading diagnostics.
        const ticket = ++refreshSeq
        refreshInFlight = true
        try {
            return await loadBoard(shellState.directory, ticket)
        } finally {
            if (ticket === refreshSeq) refreshInFlight = false
        }
    }

    async function focus(session) {
        const nextDirectory = session ? session.directory : ""
        const sessionChanged = !session || session.id !== board.sessionId || nextDirectory !== shell.state().directory
        if (session) {
            const availability = ports.surface.availability(session.id)
            const preferred = preferredView(board.viewMode, availability)
            board = {
                ...board,
                sessionId: session.id,
                viewMode: preferred.mode,
                viewForced: preferred.forced,
            }
        }
        if (sessionChanged) clearReadModel()
        return refresh(nextDirectory)
    }

    async function runTick() {
        const root = shell.state().directory
        if (!root) {
            ports.notify("no workspace folder is available", "error")
            return snapshot()
        }
        const next = await shell.runTick()
        if (next.busy) return snapshot()
        if (next.error) {
            ports.notify(next.error, "error")
            return snapshot()
        }
        ports.notify(next.notice, "default")
        await loadBoard(next.directory)
        return snapshot()
    }

    async function lifecycle(run, successNotice) {
        const root = shell.state().directory
        if (!root) {
            ports.notify("no workspace folder is available", "error")
            return snapshot()
        }
        const next = await run(shell)
        if (next.busy) return snapshot()
        if (next.error) {
            ports.notify(next.error, "error")
            return snapshot()
        }
        const shown =
            typeof successNotice === "function" ? successNotice(next) : { text: successNotice, variant: "success" }
        ports.notify(shown.text, shown.variant)
        await loadBoard(next.directory)
        return snapshot()
    }

    function pauseFleet() {
        return lifecycle((controller) => controller.pauseFleet(), "Auto ticks paused.")
    }

    async function restartLoop(session) {
        if (restarting) return snapshot()
        const root = requireRoot()
        if (!root) return snapshot()
        restarting = true
        board = { ...board, restarting: true }
        publish()
        try {
            const loop = board.loop || shell.state().loop
            const expected = loop && loop.session
            const parent = (session && session.id) || board.sessionId || ""
            const options = {}
            if (expected) options.expectedSession = expected
            if (parent) options.parent = parent
            const reply = await ports.bridge.command.restartLoop(root, options)
            if (shell.state().directory === root) {
                const toast = loopRestartToast(reply)
                ports.notify(toast.text, toast.variant)
                await loadBoard(root)
            }
        } catch (error) {
            if (shell.state().directory === root) ports.notify(message(error), "error")
        } finally {
            restarting = false
            board = { ...board, restarting: false }
            publish()
        }
        return snapshot()
    }

    function resumeFleet() {
        return lifecycle(
            (controller) => controller.resumeFleet(),
            (next) =>
                next.noticeVariant === "default"
                    ? { text: next.notice, variant: "default" }
                    : { text: "Auto ticks resumed.", variant: "success" },
        )
    }

    function togglePause() {
        return board.status && board.status.paused ? resumeFleet() : pauseFleet()
    }

    async function add() {
        const root = requireRoot()
        if (!root) return snapshot()
        const title = await ports.dialogs.prompt({ title: "Add task", placeholder: "Thin vertical slice" })
        if (typeof title !== "string" || title.trim().length === 0) return snapshot()
        const acceptance = await ports.dialogs.prompt({
            title: "Acceptance criteria",
            placeholder: "What must be true when this is done?",
        })
        const criteria = typeof acceptance === "string" ? acceptance : ""
        try {
            const response = await ports.bridge.command.call(root, "add", {
                title: title.trim(),
                acceptance: criteria,
                ready: criteria.length > 0,
            })
            const created = response.result && response.result.id ? response.result.id : "Task"
            ports.notify(`${created} created.`, "success")
            await loadBoard(root)
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function search() {
        const root = requireRoot()
        if (!root) return snapshot()
        const query = await ports.dialogs.prompt({
            title: "Filter tasks",
            initial: board.filter,
            placeholder: "Filter tasks…",
        })
        if (typeof query !== "string") return snapshot()
        board = { ...board, filter: query }
        publish()
        return snapshot()
    }

    function setFilter(value) {
        board = { ...board, filter: typeof value === "string" ? value : "" }
        publish()
        return snapshot()
    }

    function clearFilter() {
        return setFilter("")
    }

    async function chooseBoardTags() {
        const root = requireRoot()
        if (!root) return snapshot()
        const value = await ports.dialogs.prompt({
            title: "Filter by tags",
            placeholder: "tags, separated by spaces or commas",
        })
        if (typeof value !== "string") return snapshot()
        board = { ...board, tagFilters: withBoardTagInput(board.tagFilters, value) }
        publish()
        return snapshot()
    }

    async function chooseColumnTags(column) {
        const root = requireRoot()
        if (!root) return snapshot()
        const match = BOARD_COLUMNS.find((item) => item.id === column)
        const title = match ? match.title : column
        const value = await ports.dialogs.prompt({
            title: `Filter ${title} by tags`,
            placeholder: "tags, separated by spaces or commas",
        })
        if (typeof value !== "string") return snapshot()
        board = { ...board, tagFilters: withColumnTagInput(board.tagFilters, column, value) }
        publish()
        return snapshot()
    }

    async function chooseSort(column) {
        const current = columnSort(board.sort.columns, column)
        const choice = await ports.dialogs.select({
            title: sortDialogTitle(column),
            options: sortChoiceOptions(column).map((item) => ({ value: item.id, label: item.label })),
            value: current ? current.key : "default",
        })
        if (typeof choice !== "string") return snapshot()
        board = { ...board, sort: applyColumnSort(board.sort, column, choice) }
        publish()
        return snapshot()
    }

    function flipSort(column) {
        board = { ...board, sort: flipColumnSort(board.sort, column) }
        publish()
        return snapshot()
    }

    function toggleSync() {
        board = { ...board, sort: toggleSortSync(board.sort) }
        publish()
        return snapshot()
    }

    async function refreshRules() {
        const root = shell.state().directory
        if (!root) {
            board = {
                ...board,
                rules: { ...board.rules, loading: false, error: "no workspace folder is available" },
            }
            publish()
            return snapshot()
        }
        board = { ...board, rules: { ...board.rules, loading: true, error: "" } }
        publish()
        try {
            const response = await ports.bridge.query.call(root, "rules", { include_inactive: false })
            const result = response.result
            const rules = result && Array.isArray(result.rules) ? result.rules : []
            board = { ...board, rules: { ...board.rules, rules, loading: false } }
        } catch (error) {
            board = { ...board, rules: { ...board.rules, loading: false, error: message(error) } }
        }
        publish()
        return snapshot()
    }

    // The board popup returns after the task dialog only in popup mode, and
    // never over a side panel that is already showing the board.
    function shouldRestorePopup() {
        return board.viewMode === "popup" && !ports.view.panelOpen()
    }

    function openRules() {
        detailSeq += 1
        const hadDetail = Boolean(board.detail.id)
        const restorePopup = hadDetail && shouldRestorePopup()
        const data = { sessionId: board.sessionId, directory: shell.state().directory }
        board = {
            ...board,
            detail: { ...EMPTY_DETAIL, history: [] },
            rules: { ...board.rules, open: true },
            glossary: { ...board.glossary, open: false },
        }
        publish()
        if (hadDetail) ports.taskDialog.close()
        if (restorePopup) ports.view.openPopup(data)
        return refreshRules()
    }

    function closeRules() {
        board = { ...board, rules: { ...board.rules, open: false } }
        publish()
        return snapshot()
    }

    function openGlossary() {
        detailSeq += 1
        const hadDetail = Boolean(board.detail.id)
        const restorePopup = hadDetail && shouldRestorePopup()
        const data = { sessionId: board.sessionId, directory: shell.state().directory }
        board = {
            ...board,
            detail: { ...EMPTY_DETAIL, history: [] },
            rules: { ...board.rules, open: false },
            glossary: { ...board.glossary, open: true },
        }
        publish()
        if (hadDetail) ports.taskDialog.close()
        if (restorePopup) ports.view.openPopup(data)
        return refreshGlossary()
    }

    async function refreshGlossary() {
        const root = shell.state().directory
        if (!root) {
            board = {
                ...board,
                glossary: { ...board.glossary, loading: false, error: "no workspace folder is available" },
            }
            publish()
            return snapshot()
        }
        board = { ...board, glossary: { ...board.glossary, loading: true, error: "" } }
        publish()
        try {
            const response = await ports.bridge.query.call(root, "glossary", {})
            const result = response.result
            const terms = result && Array.isArray(result.terms) ? result.terms : []
            board = { ...board, glossary: { ...board.glossary, terms, loading: false } }
        } catch (error) {
            board = { ...board, glossary: { ...board.glossary, loading: false, error: message(error) } }
        }
        publish()
        return snapshot()
    }

    function closeGlossary() {
        board = { ...board, glossary: { ...board.glossary, open: false } }
        publish()
        return snapshot()
    }

    async function addRule() {
        const root = requireRoot()
        if (!root) return snapshot()
        const title = await ports.dialogs.prompt({
            title: "New project rule",
            placeholder: "Short name, e.g. no unnecessary heap allocations",
        })
        if (typeof title !== "string" || title.trim().length === 0) return snapshot()
        const text = await ports.dialogs.prompt({
            title: "Rule requirement",
            placeholder: "What must future work do or avoid?",
        })
        if (typeof text !== "string" || text.trim().length === 0) return snapshot()
        const severity = await ports.dialogs.select({
            title: "Severity",
            options: [
                { value: "must", label: "Must" },
                { value: "should", label: "Should" },
            ],
        })
        if (typeof severity !== "string") return snapshot()
        const kind = await ports.dialogs.select({
            title: "Rule kind",
            options: [
                { value: "requirement", label: "Requirement" },
                { value: "policy", label: "Policy" },
                { value: "convention", label: "Convention" },
                { value: "prevention", label: "Prevention" },
            ],
        })
        if (typeof kind !== "string") return snapshot()
        const scope = await ports.dialogs.prompt({
            title: "Scope globs",
            placeholder: "Comma-separated paths; blank = repo-wide",
        })
        const check = await ports.dialogs.prompt({
            title: "Optional check command",
            placeholder: "Automated command that enforces this rule",
        })
        const checkText = typeof check === "string" ? check.trim() : ""
        try {
            const response = await ports.bridge.command.call(root, "rule_add", {
                title: title.trim(),
                text: text.trim(),
                severity,
                kind,
                scope: typeof scope === "string" ? scope : "",
                check: checkText || undefined,
                enforcement: checkText ? "command" : "review",
                source: "user",
            })
            const id = response.result && response.result.id ? response.result.id : "Rule"
            ports.notify(`${id} remembered.`, "success")
            await refreshRules()
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function archiveRule(rule) {
        const root = requireRoot()
        if (!root) return snapshot()
        const confirmed = await ports.dialogs.confirm({
            title: `Archive ${rule.id}?`,
            body: rule.title,
            confirmLabel: "Archive",
            destructive: true,
        })
        if (confirmed !== true) return snapshot()
        try {
            await ports.bridge.command.call(root, "rule_archive", { id: rule.id })
            await refreshRules()
            ports.notify(`${rule.id} archived.`, "success")
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function updateRule(rule) {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const title = await promptRequired("Rule title", rule.title)
            const text = await promptRequired("Rule text", rule.text)
            await ports.bridge.command.call(root, "rule_update", { id: rule.id, title, text })
            await refreshRules()
            ports.notify(`${rule.id} updated.`, "success")
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function reviewTaskFlow(statusMethod, commandMethod, label, after) {
        const root = shell.state().directory
        const statusResponse = await ports.bridge.query.call(root, statusMethod, {})
        const status = statusResponse.result || {}
        if (!status.due) {
            await ports.dialogs.alert({ title: label, body: "Not due" })
            return
        }
        const suffix = status.task_id ? ` (${status.task_id})` : ""
        await confirmRequired(label, `A ${label.toLowerCase()} is due${suffix}. Create or reuse its task?`)
        const createdResponse = await ports.bridge.command.call(root, commandMethod, {})
        const created = createdResponse.result || {}
        ports.notify(
            created.created ? `Review task ${created.task_id} created` : `Review task ${created.task_id} already open`,
            created.created ? "success" : "default",
        )
        await after()
    }

    async function reviewRules() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            await reviewTaskFlow("rules_review_status", "rules_review", "Rules review", refreshRules)
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Rules review failed: ${message(error)}`, "error")
        }
        return snapshot()
    }

    async function loadDetail(id, history) {
        const root = shell.state().directory
        const directory = root || ""
        const wasOpen = Boolean(board.detail.id)
        if (!root) {
            board = {
                ...board,
                rules: { ...board.rules, open: false },
                glossary: { ...board.glossary, open: false },
                detail: { ...EMPTY_DETAIL, history, id, error: "no workspace folder is available" },
            }
            publish()
            if (!wasOpen) ports.taskDialog.open({ sessionId: board.sessionId, directory })
            return snapshot()
        }
        const seq = ++detailSeq
        board = {
            ...board,
            rules: { ...board.rules, open: false },
            glossary: { ...board.glossary, open: false },
            detail: { id, history, task: null, loading: true, error: "" },
        }
        publish()
        if (!wasOpen) ports.taskDialog.open({ sessionId: board.sessionId, directory })
        try {
            const response = await ports.bridge.query.call(root, "show", { id, reviews: true })
            if (seq !== detailSeq) return snapshot()
            board = { ...board, detail: { ...board.detail, task: response.result || null, loading: false } }
        } catch (error) {
            if (seq !== detailSeq) return snapshot()
            board = { ...board, detail: { ...board.detail, error: message(error), loading: false } }
        }
        publish()
        return snapshot()
    }

    function openTask(id) {
        return loadDetail(id, [])
    }

    function openLinkedTask(id) {
        if (!id || id === board.detail.id) return Promise.resolve(snapshot())
        const history = board.detail.id ? [...board.detail.history, board.detail.id] : board.detail.history
        return loadDetail(id, history)
    }

    function backDetail() {
        if (board.detail.history.length === 0) return Promise.resolve(snapshot())
        const target = board.detail.history[board.detail.history.length - 1]
        return loadDetail(target, board.detail.history.slice(0, -1))
    }

    function jumpDetail(id, index) {
        if (id === board.detail.id) return Promise.resolve(snapshot())
        return loadDetail(id, board.detail.history.slice(0, index))
    }

    function refreshDetail() {
        if (!board.detail.id) return Promise.resolve(snapshot())
        return loadDetail(board.detail.id, board.detail.history)
    }

    function closeDetailOverlay(hadDetail, restorePopup, data) {
        if (hadDetail) ports.taskDialog.close()
        if (restorePopup) ports.view.openPopup(data)
    }

    function closeDetail() {
        detailSeq += 1
        const hadDetail = Boolean(board.detail.id)
        const restorePopup = hadDetail && shouldRestorePopup()
        const data = { sessionId: board.sessionId, directory: shell.state().directory }
        board = { ...board, detail: { ...EMPTY_DETAIL, history: [] } }
        publish()
        closeDetailOverlay(hadDetail, restorePopup, data)
        return snapshot()
    }

    function dismissDetail() {
        const hadDetail = Boolean(board.detail.id)
        if (!hadDetail) return snapshot()
        detailSeq += 1
        const restorePopup = shouldRestorePopup()
        const data = { sessionId: board.sessionId, directory: shell.state().directory }
        board = { ...board, detail: { ...EMPTY_DETAIL, history: [] } }
        publish()
        if (restorePopup) ports.view.openPopup(data)
        return snapshot()
    }

    async function addAttachment() {
        const root = requireRoot()
        if (!root) return snapshot()
        const id = board.detail.id
        if (!id) {
            ports.notify("Open a task first.", "default")
            return snapshot()
        }
        try {
            const fileName = await promptRequired("Attachment file name")
            const mediaType = await promptRequired("Attachment media type")
            const content = await promptRequired("Attachment content (base64)")
            await ports.bridge.command.call(root, "attach_file", {
                id,
                file_name: fileName,
                media_type: mediaType,
                content,
            })
            ports.notify(`${id} attachment added`, "success")
            await refreshDetail()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Attachment add failed: ${message(error)}`, "error")
        }
        return snapshot()
    }

    async function openAttachment(attachment) {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const response = await ports.bridge.query.call(root, "open_attachment", {
                id: board.detail.id,
                attachment_id: attachment.id,
            })
            const opened = response.result || {}
            await ports.dialogs.alert({
                title: `Attachment ${attachment.displayName}`,
                body: [
                    `${attachment.mediaType} · ${attachment.sizeLabel}`,
                    `sha256 ${attachment.sha256}`,
                    `stored ${attachment.storagePath}`,
                    `bytes ${defaultTo(opened.content_base64, "").length}`,
                ].join("\n"),
            })
        } catch (error) {
            ports.notify(`Attachment open failed: ${message(error)}`, "error")
        }
        return snapshot()
    }

    async function removeAttachment(attachment) {
        const root = requireRoot()
        if (!root) return snapshot()
        const id = board.detail.id
        try {
            await confirmRequired("Remove attachment", `Remove ${attachment.displayName}?`)
            await ports.bridge.command.call(root, "remove_attachment", {
                id,
                attachment_id: attachment.id,
            })
            ports.notify(`${id} attachment removed`, "success")
            await refreshDetail()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Attachment remove failed: ${message(error)}`, "error")
        }
        return snapshot()
    }

    async function runTaskAction(root, task, action) {
        const id = task.id
        const call = (method, params = {}) => ports.bridge.command.call(root, method, { id, ...params })
        try {
            switch (action) {
                case "claim": {
                    const owner = await promptRequired("Claim owner", "tui")
                    await call("claim", { owner })
                    ports.notify(`${id} claimed`, "success")
                    break
                }
                case "attach": {
                    const session = await promptRequired("Session id to attach")
                    await call("attach", { session })
                    ports.notify(`${id} attached`, "success")
                    break
                }
                case "checkpoint": {
                    const note = await promptRequired("Checkpoint note")
                    const next = await promptText("Next step", "")
                    await call("checkpoint", { note, next })
                    ports.notify(`${id} checkpointed`, "success")
                    break
                }
                case "handoff": {
                    const note = await promptRequired("Handoff note")
                    const next = await promptRequired("Next step")
                    await call("handoff", { note, next })
                    ports.notify(`${id} handed off`, "success")
                    break
                }
                case "submit": {
                    const summary = await promptText("Submit summary", "")
                    const evidence = await promptText("Evidence", "")
                    await call("submit", { summary, evidence })
                    ports.notify(`${id} submitted`, "success")
                    break
                }
                case "review": {
                    const family = await selectRequired(
                        "Review role",
                        [
                            { value: "fallback", label: "Fallback" },
                            { value: "secondary", label: "Secondary" },
                            { value: "primary", label: "Primary" },
                        ],
                        "fallback",
                    )
                    const verdict = await selectRequired(
                        "Verdict",
                        [
                            { value: "APPROVE", label: "Approve" },
                            { value: "APPROVE_WITH_NOTES", label: "Approve with notes" },
                            { value: "BLOCK", label: "Block" },
                        ],
                        "APPROVE",
                    )
                    const summary = await promptText("Review summary", "")
                    const findings = await promptText("Findings (file:line)", "")
                    await call("review", { family, verdict, summary, findings })
                    ports.notify(`${id} review recorded`, "success")
                    break
                }
                case "verify": {
                    const status = await selectRequired(
                        "Verification",
                        [
                            { value: "PASS", label: "PASS" },
                            { value: "FAIL", label: "FAIL" },
                        ],
                        "PASS",
                    )
                    const evidence = await promptText("Verification evidence", "")
                    await call("verify", { status, evidence })
                    ports.notify(`${id} verification recorded`, "success")
                    break
                }
                case "finish": {
                    await confirmRequired("Finish task", `Finish ${id} now?`)
                    const summary = await promptText("Finish summary", "")
                    const degraded = await promptText("Degraded review reason (optional)", "")
                    await call("finish", { summary, ...(degraded ? { degraded_review: degraded } : {}) })
                    ports.notify(`${id} finished`, "success")
                    break
                }
                case "deliver": {
                    await confirmRequired("Deliver", `Push ${id} and create/reuse its PR/MR?`)
                    await call("deliver")
                    ports.notify(`${id} delivery started`, "success")
                    break
                }
                case "delivery": {
                    const response = await call("delivery")
                    const result = response.result || {}
                    const number = result.pull_request_number ? `#${result.pull_request_number}` : ""
                    ports.notify(`Delivery ${number} ${defaultTo(result.checks_state, "refreshed")}`, "default")
                    break
                }
                case "delivery_review": {
                    const verdict = await selectRequired(
                        "Delivery review",
                        [
                            { value: "APPROVE", label: "Approve" },
                            { value: "APPROVE_WITH_NOTES", label: "Approve with notes" },
                            { value: "BLOCK", label: "Block" },
                        ],
                        "APPROVE",
                    )
                    const reviewer = await promptRequired("Reviewer", "tui")
                    const summary = await promptText("Summary", "")
                    await call("delivery_review", { verdict, reviewer, summary })
                    ports.notify(`${id} delivery review recorded`, "success")
                    break
                }
                case "merge": {
                    await confirmRequired("Merge delivery", `Merge the PR/MR for ${id}?`)
                    await call("merge_pr")
                    ports.notify(`${id} merge requested`, "success")
                    break
                }
                case "refine": {
                    const field = await selectRequired(
                        "Refine field",
                        [
                            { value: "title", label: "Title" },
                            { value: "body", label: "Body" },
                            { value: "acceptance", label: "Acceptance" },
                            { value: "touches", label: "Touches" },
                            { value: "size", label: "Size" },
                            { value: "risk", label: "Risk" },
                            { value: "priority", label: "Priority" },
                            { value: "review_count", label: "Review count" },
                            { value: "verify_required", label: "Verify required" },
                        ],
                        "priority",
                    )
                    const params = { ready: false }
                    if (field === "size") {
                        params.size = await selectRequired(
                            "Size",
                            ["XS", "S", "M", "L"].map((value) => ({ value, label: value })),
                            task.size,
                        )
                    } else if (field === "risk") {
                        params.risk = await selectRequired(
                            "Risk",
                            ["low", "standard", "risky"].map((value) => ({ value, label: value })),
                            task.risk,
                        )
                    } else if (field === "verify_required") {
                        params.verify_required = !task.verify_required
                    } else if (field === "touches") {
                        const value = await promptText("Touches (comma separated)", task.touches.join(", "))
                        params.touches = value
                            .split(",")
                            .map((item) => item.trim())
                            .filter(Boolean)
                    } else {
                        const value = await promptText(field, editableValue(task[field]))
                        if (field === "priority" || field === "review_count") {
                            const number = Number.parseInt(value, 10)
                            if (!Number.isFinite(number)) return snapshot()
                            params[field] = number
                        } else {
                            params[field] = value
                        }
                    }
                    await call("refine", params)
                    ports.notify(`${id} refined`, "success")
                    break
                }
                case "dep": {
                    const dependsOn = await promptRequired("Depends on task id")
                    await call("dep", { depends_on: [dependsOn] })
                    ports.notify(`${id} dependency added`, "success")
                    break
                }
                case "block": {
                    const reason = await promptRequired("Block reason")
                    await confirmRequired("Block task", `Block ${id}?\n\n${reason}`)
                    await call("block", { reason })
                    ports.notify(`${id} blocked`, "default")
                    break
                }
                case "unblock": {
                    await confirmRequired("Unblock task", `Return ${id} to the board?`)
                    await call("unblock")
                    ports.notify(`${id} unblocked`, "success")
                    break
                }
                case "cancel": {
                    const reason = await promptRequired("Cancel reason")
                    await confirmRequired("Cancel task", `Cancel ${id}?\n\n${reason}`)
                    await call("cancel", { reason })
                    ports.notify(`${id} cancelled`, "default")
                    break
                }
                case "retry": {
                    await confirmRequired("Retry task", `Retry ${id}?`)
                    await call("retry")
                    ports.notify(`${id} retried`, "success")
                    break
                }
                case "archive": {
                    const reason = await promptRequired("Archive reason", "archived from TUI")
                    await confirmRequired("Archive task", `Archive ${id}?`)
                    await call("archive", { reason })
                    ports.notify(`${id} archived`, "success")
                    break
                }
                case "restore": {
                    await confirmRequired("Restore task", `Restore ${id} to the board?`)
                    await call("restore")
                    ports.notify(`${id} restored`, "success")
                    break
                }
                case "rules": {
                    const response = await ports.bridge.query.call(root, "rules", {
                        touches: task.touches,
                        include_inactive: true,
                    })
                    const data = response.result || {}
                    await ports.dialogs.alert({
                        title: `Rules for ${id}`,
                        body: data.markdown || `${data.count || 0} rules`,
                    })
                    break
                }
            }
            await loadBoard(root)
            await refreshDetail()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`${TASK_ACTION_LABELS[action]} failed: ${message(error)}`, "error")
        }
        return snapshot()
    }

    async function taskActions(preset) {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            let id = preset || board.detail.id
            if (!id) {
                let tasks = board.tasks
                try {
                    const response = await ports.bridge.query.call(root, "list", { include_archived: true })
                    if (Array.isArray(response.result)) tasks = response.result
                } catch {
                    // Fall back to the loaded board projection when the list query is unavailable.
                }
                if (tasks.length === 0) {
                    ports.notify("No tasks", "default")
                    return snapshot()
                }
                id = await selectRequired(
                    "Task actions",
                    tasks.map((task) => ({ value: task.id, label: `${task.id} · ${task.title}` })),
                )
            }
            const response = await ports.bridge.query.call(root, "show", { id, reviews: true })
            const task = response.result
            if (!task) {
                ports.notify(`Task ${id} not found`, "error")
                return snapshot()
            }
            const actions = availableTaskActions(task)
            const action = await selectRequired(
                `${task.id} · ${task.title}`,
                actions.map((value) => ({ value, label: TASK_ACTION_LABELS[value] })),
                actions[0],
            )
            if (action === "show") return openTask(id)
            return await runTaskAction(root, task, action)
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Task action failed: ${message(error)}`, "error")
            return snapshot()
        }
    }

    async function context() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const response = await ports.bridge.query.call(root, "context", {})
            const text =
                response.result && typeof response.result.text === "string" ? response.result.text : "No context."
            await ports.dialogs.alert({ title: "Workspace context", body: text })
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function rulesMenu() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const action = await selectRequired(
                "Project rules",
                [
                    { value: "list", label: "List rules" },
                    { value: "add", label: "Add rule" },
                    { value: "update", label: "Update rule" },
                    { value: "archive", label: "Archive rule" },
                    { value: "review", label: "Periodic rules review status / create" },
                ],
                "list",
            )
            if (action === "list") {
                const data = await fetchRules(root, true)
                await ports.dialogs.alert({
                    title: "Project rules",
                    body: data.markdown || `${data.count || 0} rules`,
                })
                return snapshot()
            }
            if (action === "add") {
                const title = await promptRequired("Rule title")
                const text = await promptRequired("Rule text (must/never)")
                const kind = await selectRequired(
                    "Rule kind",
                    [
                        { value: "requirement", label: "Requirement" },
                        { value: "policy", label: "Policy" },
                        { value: "convention", label: "Convention" },
                        { value: "prevention", label: "Prevention" },
                    ],
                    "requirement",
                )
                const severity = await selectRequired(
                    "Severity",
                    [
                        { value: "must", label: "Must" },
                        { value: "should", label: "Should" },
                    ],
                    "must",
                )
                await ports.bridge.command.call(root, "rule_add", { title, text, kind, severity })
                ports.notify("Rule added", "success")
                await refreshRules()
                return snapshot()
            }
            if (action === "review") {
                return reviewRules()
            }
            const data = await fetchRules(root, true)
            const rules = ruleList(data)
            const rule = await selectRequired(
                "Select rule",
                rules.map((item) => ({ value: item.id, label: `${item.id} · ${item.title}` })),
            )
            if (action === "archive") {
                await confirmRequired("Archive rule", `Archive ${rule}?`)
                await ports.bridge.command.call(root, "rule_archive", { id: rule })
                ports.notify(`${rule} archived`, "success")
            } else {
                const existing = rules.find((item) => item.id === rule) || {}
                const title = await promptRequired("Rule title", existing.title)
                const text = await promptRequired("Rule text", existing.text)
                await ports.bridge.command.call(root, "rule_update", { id: rule, title, text })
                ports.notify(`${rule} updated`, "success")
            }
            await refreshRules()
            return snapshot()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Rules action failed: ${message(error)}`, "error")
            return snapshot()
        }
    }

    async function postmortemsMenu(root) {
        const response = await ports.bridge.query.call(root, "postmortems", { include_closed: true })
        const data = response.result || {}
        const choice = await selectRequired(
            "Postmortems",
            [
                { value: "list", label: "List postmortems" },
                { value: "show", label: "Show postmortem" },
                { value: "add", label: "Add postmortem" },
                { value: "update", label: "Update postmortem" },
                { value: "close", label: "Close postmortem" },
            ],
            "list",
        )
        if (choice === "list") {
            await ports.dialogs.alert({
                title: "Postmortems",
                body: data.markdown || `${data.count || 0} postmortems`,
            })
            return
        }
        if (choice === "add") {
            const title = await promptRequired("Postmortem title")
            const rootCause = await promptRequired("Root cause")
            const resolution = await promptRequired("Resolution")
            await ports.bridge.command.call(root, "postmortem_add", {
                title,
                root_cause: rootCause,
                resolution,
            })
            ports.notify("Postmortem opened", "success")
            return
        }
        const list = ruleList({ rules: data.postmortems })
        const filtered = choice === "close" ? list.filter((item) => item.status !== "closed") : list
        const item = await selectRequired(
            "Select postmortem",
            filtered.map((entry) => ({ value: entry.id, label: `${entry.id} · ${entry.title}` })),
        )
        if (choice === "show") {
            const shown = await ports.bridge.query.call(root, "postmortem_show", { id: item })
            const pm = shown.result || {}
            await ports.dialogs.alert({
                title: `${pm.id} · ${pm.title}`,
                body: [
                    `status ${pm.status} · severity ${pm.severity}`,
                    `impact: ${orDash(pm.impact)}`,
                    `root cause: ${pm.root_cause}`,
                    `detection: ${orDash(pm.detection)}`,
                    `resolution: ${pm.resolution}`,
                    `prevention: ${orDash(pm.prevention)}`,
                    `rules: ${joinDash(pm.rule_ids)}`,
                    `gates: ${joinDash(pm.gate_task_ids)}`,
                ].join("\n"),
            })
            return
        }
        if (choice === "close") {
            await confirmRequired("Close postmortem", `Close ${item}?`)
            await ports.bridge.command.call(root, "postmortem_close", { id: item })
            ports.notify(`${item} closed`, "success")
            return
        }
        const existing = list.find((entry) => entry.id === item) || {}
        const title = await promptRequired("Title", existing.title)
        const summary = await promptText("Summary", existing.summary)
        const status = await selectRequired(
            "Status",
            [
                { value: "open", label: "Open" },
                { value: "monitoring", label: "Monitoring" },
                { value: "closed", label: "Closed" },
            ],
            existing.status === "closed" ? "closed" : existing.status === "monitoring" ? "monitoring" : "open",
        )
        const rootCause = await promptRequired("Root cause", existing.root_cause)
        const resolution = await promptRequired("Resolution", existing.resolution)
        const prevention = await promptText("Prevention", existing.prevention)
        await ports.bridge.command.call(root, "postmortem_update", {
            id: item,
            title,
            summary,
            status,
            root_cause: rootCause,
            resolution,
            prevention,
        })
        ports.notify(`${item} updated`, "success")
    }

    async function maintenanceMenu() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const action = await selectRequired("Maintenance", [
                { value: "rules", label: "Rules" },
                { value: "rules_review", label: "Rules review" },
                { value: "rules_complete", label: "Complete rules review" },
                { value: "postmortems", label: "Postmortems" },
                { value: "board_review", label: "Board review" },
                { value: "board_complete", label: "Complete board review" },
            ])
            if (action === "rules") return rulesMenu()
            if (action === "rules_review") {
                await reviewTaskFlow("rules_review_status", "rules_review", "Rules review", refreshRules)
                return snapshot()
            }
            if (action === "rules_complete") {
                await confirmRequired("Complete rules review", "Mark the current rules review complete?")
                await ports.bridge.command.call(root, "rules_review_complete", {})
                ports.notify("Rules review completed", "success")
                await refreshRules()
            } else if (action === "postmortems") {
                await postmortemsMenu(root)
                await loadBoard(root)
            } else if (action === "board_review") {
                await reviewTaskFlow("board_review_status", "board_review", "Board review", () => loadBoard(root))
            } else {
                await confirmRequired("Complete board review", "Mark the current board review complete?")
                await ports.bridge.command.call(root, "board_review_complete", {})
                ports.notify("Board review completed", "success")
                await loadBoard(root)
            }
            return snapshot()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Maintenance action failed: ${message(error)}`, "error")
            return snapshot()
        }
    }

    function normalizeMapping(mapping) {
        const normalized = { ...DEFAULT_SYNC_MAPPING }
        for (const [key, value] of Object.entries(defaultTo(mapping, {}))) {
            if (value === null || value === undefined) continue
            normalized[key] = value
        }
        return normalized
    }

    function syncDraftFor(root, status) {
        const stored = syncDrafts.get(root)
        if (stored) return stored
        const config = defaultTo(status.config, {})
        const boardConfig = defaultTo(config.board, {})
        return {
            provider: config.provider === "gitlab" ? "gitlab" : "github",
            mode:
                config.mode === "import" || config.mode === "export" || config.mode === "bidirectional"
                    ? config.mode
                    : "bidirectional",
            owner: defaultTo(boardConfig.owner, ""),
            repo: defaultTo(boardConfig.repo, ""),
            number: boardConfig.number === undefined ? "" : String(boardConfig.number),
            name: defaultTo(boardConfig.name, ""),
            importNew: defaultTo(config.import_new, true),
            exportNew: defaultTo(config.export_new, false),
            closeRemoteOnDone: defaultTo(config.close_remote_on_done, false),
            conflictPolicy: config.conflict_policy === "block" ? "block" : "skip",
            mapping: normalizeMapping(config.mapping),
        }
    }

    async function collectSyncConfig(root, status) {
        const current = syncDraftFor(root, status)
        const provider = await selectRequired(
            "Provider",
            [
                { value: "github", label: "GitHub" },
                { value: "gitlab", label: "GitLab" },
            ],
            current.provider,
        )
        const mode = await selectRequired(
            "Sync mode",
            [
                { value: "bidirectional", label: "Bidirectional" },
                { value: "import", label: "Pull/import only" },
                { value: "export", label: "Push/export only" },
            ],
            current.mode,
        )
        const owner = await promptText("Board owner/group", current.owner)
        const repo = await promptText("Repository (optional full project path)", current.repo)
        const numberText = await promptText("Project/board number (optional)", current.number)
        const name = await promptText("Board name (optional)", current.name)
        const importNewChoice = await selectRequired(
            "Import new remote issues",
            [
                { value: "true", label: "Yes" },
                { value: "false", label: "No" },
            ],
            String(current.importNew),
        )
        const exportNewChoice = await selectRequired(
            "Export new local tasks",
            [
                { value: "false", label: "No" },
                { value: "true", label: "Yes, create remote items" },
            ],
            String(current.exportNew),
        )
        const closeRemoteChoice = await selectRequired(
            "Close remote items when Fleet is Done",
            [
                { value: "false", label: "Never (safe)" },
                { value: "true", label: "Requested (not applied; never closes)" },
            ],
            String(current.closeRemoteOnDone),
        )
        const conflictPolicy = await selectRequired(
            "Conflict policy",
            [
                { value: "skip", label: "Skip and mark conflict" },
                { value: "block", label: "Block the Fleet task" },
            ],
            current.conflictPolicy,
        )
        const mapping = {}
        for (const key of SYNC_MAPPING_KEYS) {
            mapping[key] = await promptText(`Mapping: ${key}`, current.mapping[key])
        }
        let number
        if (numberText) {
            number = Number.parseInt(numberText, 10)
            if (!Number.isFinite(number)) {
                ports.notify("Board number must be numeric", "error")
                return undefined
            }
        }
        const boardConfig = { owner }
        if (repo) boardConfig.repo = repo
        if (number !== undefined) boardConfig.number = number
        if (name) boardConfig.name = name
        const importNew = importNewChoice === "true"
        const exportNew = exportNewChoice === "true"
        const closeRemoteOnDone = closeRemoteChoice === "true"
        syncDrafts.set(root, {
            provider,
            mode,
            owner,
            repo,
            number: numberText,
            name,
            importNew,
            exportNew,
            closeRemoteOnDone,
            conflictPolicy,
            mapping,
        })
        const config = {
            provider,
            mode,
            board: boardConfig,
            mapping,
            import_new: importNew,
            export_new: exportNew,
            close_remote_on_done: closeRemoteOnDone,
            conflict_policy: conflictPolicy,
        }
        const boardLine = `board ${orDash(owner)}${repo ? `/${repo}` : ""}${number !== undefined ? `#${number}` : ""}${name ? ` (${name})` : ""}`
        const summary = [
            `${provider}/${mode}`,
            boardLine,
            `import_new=${importNew} export_new=${exportNew} close_remote_on_done=${closeRemoteOnDone} conflict_policy=${conflictPolicy}`,
            `mapping ${SYNC_MAPPING_KEYS.map((key) => `${key}=${mapping[key]}`).join(", ")}`,
        ].join("\n")
        return { config, summary }
    }

    async function syncMenu() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const statusResponse = await ports.bridge.query.call(root, "sync_status", {})
            const status = statusResponse.result || {}
            const action = await selectRequired(
                "Board sync",
                [
                    { value: "status", label: "Status" },
                    { value: "plan", label: "Plan" },
                    { value: "enable", label: "Enable" },
                    { value: "now", label: "Sync now" },
                    { value: "disable", label: "Disable" },
                ],
                "status",
            )
            if (action === "status") {
                const config = defaultTo(status.config, {})
                const boardConfig = defaultTo(config.board, {})
                const mapping = defaultTo(config.mapping, {})
                await ports.dialogs.alert({
                    title: "Board sync",
                    body: [
                        `config: ${
                            status.config_exists
                                ? `${config.provider}/${config.mode} enabled=${config.enabled}`
                                : "missing"
                        }`,
                        `board: ${orDash(boardConfig.owner)}${boardConfig.repo ? `/${boardConfig.repo}` : ""}${boardConfig.number ? `#${boardConfig.number}` : ""}`,
                        `flags: import_new=${config.import_new} export_new=${config.export_new} close_remote_on_done=${config.close_remote_on_done} conflict_policy=${config.conflict_policy}`,
                        `mapping: ${
                            Object.entries(mapping)
                                .map(([key, value]) => `${key}=${value}`)
                                .join(", ") || PLACEHOLDER
                        }`,
                        `links: ${status.link_count} ${JSON.stringify(status.by_status)}`,
                        `last: ${defaultTo(status.state, {}).last_run_at ?? "never"} · ${defaultTo(status.state, {}).last_result ?? PLACEHOLDER}`,
                        `conflicts: ${defaultTo(status.state, {}).conflicts}`,
                    ].join("\n"),
                })
                return snapshot()
            }
            if (action === "disable") {
                await confirmRequired("Disable sync", "Stop future board sync? Remote items are left untouched.")
                await ports.bridge.command.call(root, "sync_disable", {})
                ports.notify("Board sync disabled", "success")
                await loadBoard(root)
                return snapshot()
            }
            if (action === "now") {
                const dryRunChoice = await selectRequired(
                    "Sync mode",
                    [
                        { value: "false", label: "Apply safe actions" },
                        { value: "true", label: "Dry run" },
                    ],
                    "false",
                )
                const dryRun = dryRunChoice === "true"
                if (!dryRun) {
                    await confirmRequired("Sync now", "Apply imports, export_new creates, and mapped-field pushes?")
                }
                const response = await ports.bridge.command.call(root, "sync_now", { dry_run: dryRun })
                const result = response.result || {}
                ports.notify(
                    `sync: +${result.imported} pull ${result.pulled} push ${result.pushed} conflicts ${result.conflicts}`,
                    result.conflicts > 0 ? "error" : "success",
                )
                await loadBoard(root)
                return snapshot()
            }
            const collected = await collectSyncConfig(root, status)
            if (!collected) return snapshot()
            const planResponse = await ports.bridge.query.call(root, "sync_plan", collected.config)
            const plan = planResponse.result || {}
            const planBoard = defaultTo(plan.board, {})
            const boardLabel = planBoard.exists
                ? defaultTo(defaultTo(planBoard.name, planBoard.url), "found")
                : "missing"
            const boardError = planBoard.error ? ` (${planBoard.error})` : ""
            const actions = Array.isArray(plan.actions) ? plan.actions : []
            const actionText =
                actions
                    .map(
                        (item) =>
                            `${item.action}${item.task_id ? ` ${item.task_id}` : ""}${item.remote_id ? ` ${item.remote_id}` : ""}`,
                    )
                    .join(", ") || "none"
            const warnings = Array.isArray(plan.warnings) ? plan.warnings : []
            const warningText =
                warnings.length > 0 ? `warnings:\n${warnings.map((item) => `- ${item}`).join("\n")}` : "warnings: none"
            const summary = [
                collected.summary,
                `board: ${boardLabel}${boardError}`,
                `remote: ${plan.remote_count} · linked: ${plan.linked_count}`,
                `actions: ${actionText}`,
                warningText,
            ].join("\n")
            if (action === "plan") {
                await ports.dialogs.alert({ title: "Sync plan", body: summary })
                return snapshot()
            }
            if (!planBoard.exists) {
                await ports.dialogs.alert({
                    title: "Sync plan",
                    body: `${summary}\n\nThe board is missing; sync was not enabled.`,
                })
                return snapshot()
            }
            await confirmRequired("Enable sync", `${summary}\n\nEnable this configuration?`)
            await ports.bridge.command.call(root, "sync_enable", { ...collected.config, confirmed: true })
            ports.notify("Board sync enabled", "success")
            await loadBoard(root)
            return snapshot()
        } catch (error) {
            if (error === CANCELLED) return snapshot()
            ports.notify(`Sync action failed: ${message(error)}`, "error")
            return snapshot()
        }
    }

    async function fleetActions() {
        const choice = await ports.dialogs.select({
            title: "Fleet actions",
            options: [
                { value: "context", label: "Workspace context" },
                { value: "loop", label: "Open loop" },
                { value: "orchestrator", label: "Orchestrator" },
                { value: "task", label: "Task actions" },
                { value: "open_rules", label: "Open rules panel" },
                { value: "rules", label: "Project rules" },
                { value: "maintenance", label: "Maintenance" },
                { value: "sync", label: "Board sync" },
                { value: "settings", label: "Settings" },
                { value: "open_glossary", label: "Open glossary" },
            ],
        })
        if (typeof choice !== "string") return snapshot()
        if (choice === "context") return context()
        if (choice === "loop") return openLoop()
        if (choice === "orchestrator") return openOrchestrator()
        if (choice === "open_rules") return openRules()
        if (choice === "open_glossary") return openGlossary()
        if (choice === "task") {
            const task = board.detail.task
            return taskActions(task ? task.id : undefined)
        }
        if (choice === "rules") return rulesMenu()
        if (choice === "maintenance") return maintenanceMenu()
        if (choice === "settings") return settingsMenu()
        return syncMenu()
    }

    function deriveSettings(source) {
        const roles = (Array.isArray(source.roles) ? source.roles : []).map((item) => ({
            role: item.role,
            model: item.model ?? null,
            effort: item.effort ?? null,
            supportsEffort: EFFORT_ROLES.includes(item.role),
            conflicted: Array.isArray(item.conflicts) && item.conflicts.length > 0,
        }))
        const modelOptions = []
        for (const role of roles) {
            if (role.model && !modelOptions.includes(role.model)) modelOptions.push(role.model)
        }
        modelOptions.sort()
        return {
            roles,
            conflicts: Array.isArray(source.conflicts) ? source.conflicts : [],
            effortLevels: Array.isArray(source.effort_levels) ? source.effort_levels : [],
            modelOptions,
            needsRecovery: source.needs_recovery === true,
            recoveryHint: source.recovery_hint ?? null,
        }
    }

    function settingsRoleLabel(role) {
        const effort = role.supportsEffort ? ` · effort ${role.effort ?? "default"}` : ""
        return `${role.role}: ${role.model ?? "unset"}${effort}${role.conflicted ? " · override" : ""}`
    }

    function settingsConflictLines(state) {
        return state.conflicts.map((conflict) => {
            const file = conflict.source_path ?? "an unknown file"
            if (typeof conflict.error === "string") return `Could not read ${file}: ${conflict.error}`
            return `Global override for ${conflict.role ?? "a role"} (${conflict.model ?? "unknown model"}) in ${file} is ignored; the fleet config wins.`
        })
    }

    function settingsReply(value) {
        return typeof value === "object" && value !== null ? value : undefined
    }

    function settingsFailure(label, reply) {
        const record = reply ?? {}
        const error = typeof record.error === "string" ? record.error : ""
        const action = typeof record.action === "string" ? record.action : ""
        const detail = error || action || "unknown error"
        const nextStep = typeof record.next_step === "string" ? record.next_step : ""
        const next = nextStep ? ` ${nextStep}` : ""
        return `${label}: ${detail}.${next}`
    }

    function settingsLoopRestartToast(reply) {
        const next = reply.next_step ? ` ${reply.next_step}` : ""
        switch (reply.action) {
            case "restarted": {
                const text = `Loop restarted. New session ${reply.session ?? "unknown"}.`
                return reply.retirement_failed
                    ? { text: `${text} The old session could not be retired.${next}`, variant: "default" }
                    : { text, variant: "success" }
            }
            case "already_replaced":
                return {
                    text: `Loop already replaced. Live session ${reply.session ?? "unknown"}.`,
                    variant: "default",
                }
            case "busy":
                return { text: `Another loop operation is running.${next}`, variant: "default" }
            case "no_session":
                return { text: `No live loop session.${next}`, variant: "default" }
            default:
                return {
                    text: `Loop restart failed: ${reply.error ?? reply.action ?? "unknown error"}.${next}`,
                    variant: "error",
                }
        }
    }

    async function offerRecovery(root, hint) {
        const apply = await ports.dialogs.confirm({
            title: "Loop recovery needed",
            body: `${hint ?? "The live Fleet loop does not use the configured model."}\n\nApply the configured models now?`,
            confirmLabel: "Recover",
        })
        if (apply !== true) return
        try {
            const response = await ports.bridge.command.call(root, "model_recover", {})
            const reply = settingsReply(response?.result)
            if (!reply || reply.ok !== true) {
                ports.notify(settingsFailure("Loop recovery failed", reply), "error")
                return
            }
            if (reply.action === "noop") {
                ports.notify(
                    typeof reply.next_step === "string" && reply.next_step
                        ? reply.next_step
                        : "No loop recovery needed.",
                    "default",
                )
                return
            }
            if (reply.action === "no-live-session") {
                ports.notify(
                    typeof reply.next_step === "string" && reply.next_step ? reply.next_step : "No live Fleet loop.",
                    "default",
                )
                return
            }
            ports.notify("Loop recovered", "success")
        } catch (error) {
            ports.notify(`Loop recovery failed: ${message(error)}`, "error")
        }
    }

    async function saveSelection(root, selection) {
        try {
            const response = await ports.bridge.command.call(root, "set_model_selections", selection)
            const saved = deriveSettings(response.result || {})
            ports.notify("Settings saved", "success")
            if (saved.needsRecovery) await offerRecovery(root, saved.recoveryHint)
            return null
        } catch (error) {
            const failure = `Settings not saved: ${message(error)}`
            ports.notify(failure, "error")
            return failure
        }
    }

    async function settingsMenu() {
        const root = requireRoot()
        if (!root) return snapshot()
        let notice = null
        for (;;) {
            let state
            try {
                const response = await ports.bridge.query.call(root, "model_selections", {})
                state = deriveSettings(response.result || {})
            } catch (error) {
                ports.notify(`Settings unavailable: ${message(error)}`, "error")
                return snapshot()
            }
            const options = [
                ...state.roles.map((role) => ({ value: `role:${role.role}`, label: settingsRoleLabel(role) })),
                ...(state.needsRecovery ? [{ value: "recover", label: "Model differs" }] : []),
                { value: "restart", label: "Restart Fleet loop" },
            ]
            const titleLines = ["Fleet settings", ...(notice ? [notice] : []), ...settingsConflictLines(state)]
            const choice = await ports.dialogs.select({
                title: titleLines.join("\n"),
                options,
            })
            if (typeof choice !== "string") return snapshot()
            if (choice === "recover") {
                await offerRecovery(root, state.recoveryHint)
                continue
            }
            if (choice === "restart") {
                const confirmed = await ports.dialogs.confirm({
                    title: "Restart loop",
                    body: "Replace the live Fleet loop with a fresh one?",
                })
                if (confirmed !== true) continue
                try {
                    const response = await ports.bridge.command.call(root, "loop_restart", {})
                    const reply = settingsReply(response?.result)
                    if (!reply || reply.ok !== true) {
                        ports.notify(settingsFailure("Loop restart failed", reply), "error")
                        continue
                    }
                    const toast = settingsLoopRestartToast(reply)
                    ports.notify(toast.text, toast.variant)
                } catch (error) {
                    ports.notify(`Loop restart failed: ${message(error)}`, "error")
                }
                continue
            }
            const role = state.roles.find((item) => `role:${item.role}` === choice)
            if (!role) continue
            const field = role.supportsEffort
                ? await ports.dialogs.select({
                      title: "Change",
                      options: [
                          { value: "model", label: "Model" },
                          { value: "effort", label: "Effort" },
                      ],
                  })
                : "model"
            if (field === "model") {
                const choice = await ports.dialogs.select({
                    title: `Model for ${role.role}`,
                    options: [
                        ...state.modelOptions.map((value) => ({ value, label: value })),
                        { value: OTHER_MODEL, label: "Other model…", description: "Type a provider/model reference" },
                    ],
                    value: role.model ?? undefined,
                })
                let model = choice
                if (choice === OTHER_MODEL) {
                    const typed = await ports.dialogs.prompt({
                        title: `Model for ${role.role}`,
                        placeholder: "provider/model",
                        initial: role.model ?? "",
                    })
                    model = typeof typed === "string" ? typed.trim() : undefined
                }
                if (model) notice = await saveSelection(root, { models: { [role.role]: model } })
            } else if (field === "effort") {
                const choice = await ports.dialogs.select({
                    title: `Effort for ${role.role}`,
                    options: state.effortLevels.map((value) => ({ value, label: value })),
                    value: role.effort ?? undefined,
                })
                if (typeof choice === "string") {
                    notice = await saveSelection(root, { efforts: { [role.role]: choice } })
                }
            }
        }
    }

    function openLoop() {
        const loop = board.loop || shell.state().loop
        if (!loop || !loop.session) {
            ports.notify("No Fleet loop yet. Run a tick first.", "default")
            return snapshot()
        }
        ports.tabs.openSession(loop.session)
        return snapshot()
    }

    function openOrchestrator() {
        const loop = board.loop || shell.state().loop
        const parent = orchestratorId(loop, board.sessionId)
        if (!parent) {
            ports.notify("No orchestrator session.", "default")
            return snapshot()
        }
        ports.tabs.openSession(parent)
        return snapshot()
    }

    async function openView(session) {
        const availability = ports.surface.availability(session.id)
        const next = preferredView(board.viewMode, availability)
        const data = { sessionId: session.id, directory: session.directory }
        board = { ...board, sessionId: session.id, viewMode: next.mode, viewForced: next.forced }
        publish()
        if (next.mode === "popup") ports.view.openPopup(data)
        else ports.view.openSide(data)
        return refresh(session.directory)
    }

    async function switchView(session) {
        if (!session || !session.directory) {
            ports.notify("Open a session first.", "default")
            return snapshot()
        }
        const availability = ports.surface.availability(session.id)
        const next = toggledView(board.viewMode, availability)
        const data = { sessionId: session.id, directory: session.directory }
        board = { ...board, sessionId: session.id, viewMode: next.mode, viewForced: next.forced }
        publish()
        if (next.forced) {
            ports.view.openPopup(data)
        } else if (next.mode === "popup") {
            ports.view.openPopup(data)
            ports.notify("Fleet board opens as a popup.", "default")
        } else {
            ports.view.closePopup()
            ports.view.openSide(data)
            ports.notify("Fleet board opens in the side panel.", "default")
        }
        await refresh(session.directory)
        return snapshot()
    }

    return {
        state: snapshot,
        refresh,
        backgroundRefresh,
        focus,
        runTick,
        togglePause,
        pauseFleet,
        resumeFleet,
        restartLoop,
        add,
        search,
        setFilter,
        clearFilter,
        chooseBoardTags,
        chooseColumnTags,
        chooseSort,
        flipSort,
        toggleSync,
        openRules,
        closeRules,
        refreshRules,
        openGlossary,
        closeGlossary,
        refreshGlossary,
        addRule,
        updateRule,
        archiveRule,
        reviewRules,
        rulesMenu,
        maintenanceMenu,
        syncMenu,
        openTask,
        openLinkedTask,
        backDetail,
        jumpDetail,
        refreshDetail,
        closeDetail,
        dismissDetail,
        addAttachment,
        openAttachment,
        removeAttachment,
        taskActions,
        context,
        fleetActions,
        openLoop,
        openOrchestrator,
        openView,
        switchView,
    }
}

module.exports = { createBoardController }
