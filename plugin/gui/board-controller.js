/* global module */

const MISSING_BOARD = /(not initialized|missing board|board not found|no fleet board)/i
const REQUIRED_PORTS = ["onChange", "bridge", "dialogs", "notify", "tabs", "view", "surface", "shellFactory", "model"]

function createBoardController(ports) {
    if (!ports || REQUIRED_PORTS.some((name) => !ports[name])) {
        throw new TypeError(
            "fleet board requires bridge, dialogs, notify, tabs, view, surface, shellFactory, model, and onChange ports",
        )
    }

    const {
        EMPTY_DETAIL,
        applyColumnSort,
        columnSort,
        coordinatorId,
        flipColumnSort,
        initialBoardState,
        message,
        preferredView,
        sortChoiceOptions,
        toggledView,
        toggleSortSync,
    } = ports.model

    let board = initialBoardState()
    let version = 0
    let refreshSeq = 0
    let loadSeq = 0
    let detailSeq = 0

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

    async function loadBoard(root) {
        const seq = ++loadSeq
        try {
            const [tasksResponse, statusResponse, loop] = await Promise.all([
                ports.bridge.query.call(root, "board_tasks", {}),
                ports.bridge.query.call(root, "status", {}),
                ports.bridge.query.loop(root),
            ])
            if (seq !== loadSeq) return snapshot()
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
        } catch (error) {
            if (seq !== loadSeq) return snapshot()
            if (MISSING_BOARD.test(message(error))) {
                board = {
                    ...board,
                    tasks: [],
                    status: null,
                    loaded: false,
                    refreshing: false,
                    fleetMissing: true,
                    error: "",
                }
            } else {
                board = { ...board, refreshing: false, error: message(error) }
            }
        }
        publish()
        return snapshot()
    }

    async function refresh(directory) {
        const ticket = ++refreshSeq
        board = { ...board, refreshing: true, error: "", notice: "", fleetMissing: false }
        publish()
        const shellState = await shell.refresh(directory)
        if (ticket !== refreshSeq) return snapshot()
        if (shellState.phase !== "ready") {
            board = { ...board, refreshing: false, loaded: false }
            publish()
            return snapshot()
        }
        if (!shellState.initialized) {
            board = {
                ...board,
                tasks: [],
                status: null,
                loop: null,
                loaded: false,
                refreshing: false,
                fleetMissing: true,
            }
            publish()
            return snapshot()
        }
        return loadBoard(shellState.directory)
    }

    async function focus(session) {
        if (session) board = { ...board, sessionId: session.id }
        return refresh(session ? session.directory : "")
    }

    async function runTick() {
        const root = shell.state().directory
        if (!root) {
            ports.notify("no workspace folder is available", "error")
            return snapshot()
        }
        const next = await shell.runTick()
        if (next.error) {
            ports.notify(next.error, "error")
            return snapshot()
        }
        ports.notify(next.notice, "default")
        await loadBoard(next.directory)
        return snapshot()
    }

    async function lifecycle(run, successText) {
        const root = shell.state().directory
        if (!root) {
            ports.notify("no workspace folder is available", "error")
            return snapshot()
        }
        const next = await run(shell)
        if (next.error) {
            ports.notify(next.error, "error")
            return snapshot()
        }
        ports.notify(successText, "success")
        await loadBoard(next.directory)
        return snapshot()
    }

    function pauseFleet() {
        return lifecycle((controller) => controller.pauseFleet(), "Auto ticks paused.")
    }

    function resumeFleet() {
        return lifecycle((controller) => controller.resumeFleet(), "Auto ticks resumed.")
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

    async function chooseSort(column) {
        const current = columnSort(board.sort.columns, column)
        const choice = await ports.dialogs.select({
            title: `Sort ${column}`,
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

    function openRules() {
        board = { ...board, rules: { ...board.rules, open: true } }
        publish()
        return refreshRules()
    }

    function closeRules() {
        board = { ...board, rules: { ...board.rules, open: false } }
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

    async function loadDetail(id, history) {
        const root = shell.state().directory
        if (!root) {
            board = {
                ...board,
                detail: { ...EMPTY_DETAIL, history, id, error: "no workspace folder is available" },
            }
            publish()
            return snapshot()
        }
        const seq = ++detailSeq
        board = { ...board, detail: { id, history, task: null, loading: true, error: "" } }
        publish()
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

    function closeDetail() {
        detailSeq += 1
        board = { ...board, detail: { ...EMPTY_DETAIL, history: [] } }
        publish()
        return snapshot()
    }

    async function taskActions(preset) {
        const root = requireRoot()
        if (!root) return snapshot()
        let id = preset || board.detail.id
        if (!id) {
            if (board.tasks.length === 0) {
                ports.notify("No tasks", "default")
                return snapshot()
            }
            const picked = await ports.dialogs.select({
                title: "Task actions",
                options: board.tasks.map((task) => ({ value: task.id, label: `${task.id} · ${task.title}` })),
            })
            if (typeof picked !== "string") return snapshot()
            id = picked
        }
        const action = await ports.dialogs.select({
            title: `Task ${id}`,
            options: [
                { value: "open", label: "Open details" },
                { value: "claim", label: "Claim" },
                { value: "unblock", label: "Unblock" },
                { value: "retry", label: "Retry" },
                { value: "block", label: "Block" },
                { value: "cancel", label: "Cancel" },
            ],
        })
        if (typeof action !== "string") return snapshot()
        if (action === "open") return openTask(id)
        let params = { id }
        if (action === "block" || action === "cancel") {
            const reason = await ports.dialogs.prompt({
                title: action === "block" ? "Block reason" : "Cancel reason",
                placeholder: "Reason",
            })
            if (typeof reason !== "string" || reason.trim().length === 0) return snapshot()
            params = { id, reason: reason.trim() }
        }
        try {
            await ports.bridge.command.call(root, action, params)
            ports.notify(`${action} sent.`, "success")
            await loadBoard(root)
            if (board.detail.id) await refreshDetail()
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function context() {
        const root = requireRoot()
        if (!root) return snapshot()
        try {
            const response = await ports.bridge.query.call(root, "context", {})
            const text =
                response.result && typeof response.result.text === "string" ? response.result.text : "No context."
            await ports.dialogs.alert({ title: "Repository context", body: text })
        } catch (error) {
            ports.notify(message(error), "error")
        }
        return snapshot()
    }

    async function fleetActions() {
        const choice = await ports.dialogs.select({
            title: "Fleet actions",
            options: [
                { value: "context", label: "Repository context" },
                { value: "loop", label: "Open loop" },
                { value: "rules", label: "Project rules" },
            ],
        })
        if (typeof choice !== "string") return snapshot()
        if (choice === "context") return context()
        if (choice === "loop") return openLoop()
        return openRules()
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

    function openCoordinator() {
        const loop = board.loop || shell.state().loop
        const parent = coordinatorId(loop, board.sessionId)
        if (!parent) {
            ports.notify("No coordinator session.", "default")
            return snapshot()
        }
        ports.tabs.openSession(parent)
        return snapshot()
    }

    async function openView(session) {
        const availability = ports.surface.availability(session.id)
        const next = preferredView(board.viewMode, availability)
        const data = { sessionId: session.id, directory: session.directory }
        board = { ...board, sessionId: session.id, viewMode: next.mode }
        publish()
        if (next.mode === "popup") ports.view.openPopup(data)
        else ports.view.openSide(data)
        return refresh(session.directory)
    }

    function switchView(session) {
        if (!session || !session.directory) {
            ports.notify("Open a session first.", "default")
            return snapshot()
        }
        const availability = ports.surface.availability(session.id)
        const next = toggledView(board.viewMode, availability)
        const data = { sessionId: session.id, directory: session.directory }
        board = { ...board, sessionId: session.id, viewMode: next.mode }
        publish()
        if (next.forced) {
            ports.view.openPopup(data)
            ports.notify("This layout opens the Fleet board as a popup.", "default")
            return snapshot()
        }
        if (next.mode === "popup") {
            ports.view.openPopup(data)
            ports.notify("Fleet board opens as a popup.", "default")
            return snapshot()
        }
        ports.view.closePopup()
        ports.view.openSide(data)
        ports.notify("Fleet board opens in the side panel.", "default")
        return snapshot()
    }

    return {
        state: snapshot,
        refresh,
        focus,
        runTick,
        togglePause,
        pauseFleet,
        resumeFleet,
        add,
        search,
        setFilter,
        clearFilter,
        chooseSort,
        flipSort,
        toggleSync,
        openRules,
        closeRules,
        refreshRules,
        addRule,
        archiveRule,
        openTask,
        openLinkedTask,
        backDetail,
        jumpDetail,
        refreshDetail,
        closeDetail,
        taskActions,
        context,
        fleetActions,
        openLoop,
        openCoordinator,
        openView,
        switchView,
    }
}

module.exports = { createBoardController }
