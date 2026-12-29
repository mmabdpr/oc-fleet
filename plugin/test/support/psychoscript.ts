import { readFileSync } from "node:fs"
import { dirname, join, resolve } from "node:path"
import { fileURLToPath } from "node:url"
import vm from "node:vm"

// Test support for the zero-build Psychoscript GUI modules. The host runs
// these files as CommonJS through its own loader; this loader mirrors that
// contract in-process so tests exercise the exact packaged source while V8
// coverage still attributes execution to the real file paths.

const pluginRoot = fileURLToPath(new URL("../../", import.meta.url))

// The installed Desktop ToastService accepts only these four variants.
const SUPPORTED_TOAST_VARIANTS = new Set(["default", "success", "error", "loading"])

export function psychoscriptPath(name: string): string {
    return join(pluginRoot, "gui", name)
}

export type LoadPsychoscriptOptions = {
    modules?: Readonly<Record<string, unknown>>
    globals?: Readonly<Record<string, unknown>>
}

export function loadPsychoscript<T>(entryPath: string, options: LoadPsychoscriptOptions = {}): T {
    const cache = new Map<string, { exports: unknown }>()
    const globalNames = Object.keys(options.globals ?? {})
    const globalValues = globalNames.map((name) => options.globals?.[name])
    const parameters = ["exports", "require", "module", "__filename", "__dirname", ...globalNames]
    const load = (filePath: string): unknown => {
        const resolved = resolve(filePath)
        const cached = cache.get(resolved)
        if (cached) return cached.exports
        const module = { exports: {} }
        cache.set(resolved, module)
        const source = readFileSync(resolved, "utf8")
        const wrapper = vm.compileFunction(source, parameters, {
            filename: resolved,
        })
        const requireFromModule = (specifier: string): unknown => {
            if (options.modules && Object.prototype.hasOwnProperty.call(options.modules, specifier)) {
                return options.modules[specifier]
            }
            if (specifier.startsWith(".")) {
                const target = specifier.endsWith(".js") ? specifier : `${specifier}.js`
                return load(resolve(dirname(resolved), target))
            }
            throw new Error(`unexpected require("${specifier}") from ${resolved}`)
        }
        wrapper(module.exports, requireFromModule, module, resolved, dirname(resolved), ...globalValues)
        return module.exports
    }
    return load(entryPath) as T
}

export type RpcTransportRequest = {
    rpcId: string
    method: string
    input: Record<string, unknown>
    directory: string
}

export type OwnedRpcResponse = {
    ok: boolean
    status: number
    json?: unknown
    text: string
    error?: string
}

export type RpcTransport = {
    send(request: RpcTransportRequest): Promise<OwnedRpcResponse>
}

export type BridgeTimers = {
    setTimer(run: () => void, ms: number): unknown
    clearTimer(handle: unknown): void
}

export type BridgeModule = {
    QUERY_METHODS: readonly string[]
    COMMAND_METHODS: readonly string[]
    createRpcBridge(options: {
        transport?: RpcTransport
        timeoutMs?: number
        commandTimeoutMs?: number
        timers?: BridgeTimers
    }): {
        query: {
            ping(root: string): Promise<unknown>
            loop(root: string): Promise<unknown>
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
        command: {
            tick(root: string, options?: { force?: boolean; parent?: string }): Promise<unknown>
            restartLoop(root: string, options?: { expectedSession?: string; parent?: string }): Promise<unknown>
            pause(root: string): Promise<unknown>
            resume(root: string): Promise<unknown>
            ensure(root: string): Promise<unknown>
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
    }
}

export type ShellState = {
    phase: "idle" | "loading" | "ready" | "error"
    directory: string
    initialized: boolean
    loop: { paused: boolean; ticks: number; parent?: string } | null
    notice: string
    noticeVariant?: BoardNotifyVariant
    error: string
    busy: boolean
    version: number
}

export type PanelModel = {
    version: string
    lines: Array<{ key: string; text: string; color: string }>
    busy: boolean
    canAct: boolean
}

export type ShellQueryPort = {
    loop(
        root: string,
    ): Promise<{ paused: boolean; ticks: number; session?: string; running?: boolean; parent?: string } | null>
}

export type ShellCommandPort = {
    ensure(root: string): Promise<{ initialized?: boolean }>
    tick(
        root: string,
        options?: { force?: boolean; parent?: string },
    ): Promise<{ started: boolean; session?: string; reason?: string }>
    pause(root: string): Promise<unknown>
    resume(root: string): Promise<unknown>
}

export type ShellController = {
    state(): ShellState
    refresh(directory: unknown): Promise<ShellState>
    runTick(parent?: string): Promise<ShellState>
    pauseFleet(): Promise<ShellState>
    resumeFleet(): Promise<ShellState>
}

export type ShellModule = {
    initialShellState(): ShellState
    panelModel(state: ShellState, signalVersion: number): PanelModel
    createShellController(ports?: {
        bridge?: { query?: ShellQueryPort; command?: ShellCommandPort }
        onChange?: (state: ShellState) => void
    }): ShellController
}

export type BoardTask = {
    id: string
    title: string
    status: string
    priority: number
    size?: string
    risk?: string
    owner?: string
    blocked_reason?: string
    acceptance?: string
    checkpoint?: string
    body?: string
    parent_id?: string
    created_at?: string
    updated_at?: string
    completed_at?: string
    started_at?: string
    integrated_at?: string
    lease_until?: string
    quota_wait?: { role: string; stage: string; since: string; reason: string }
    branch?: string
    attempts?: number
    sync_reference?: string
    archived_at?: string
    touches?: string[]
    tags?: string[]
    verify_required?: boolean
    verified?: boolean
    attachment_count?: number
    attachments?: BoardAttachment[]
    deps?: string[]
    children?: Array<{ id: string; title: string; status: string }>
    reviews?: Array<{ verdict: string; model_family: string; summary: string; at?: string }>
    verifications?: Array<{ status: string; evidence: string; at?: string }>
    events?: Array<{ at?: string; kind: string; actor?: string }>
    review_count?: number
    approvals?: number
    lease_expired?: boolean
    delivery?: {
        url?: string
        pull_request_number?: number
        checks_state?: string
        checks_passing?: number
        checks_total?: number
        checks_pending?: number
        checks_failing?: number
        review_state?: string
        mergeable?: string
        merge_state?: string
        merged?: boolean
        stack_parent_id?: string
        stack_order?: number
        base_branch?: string
    }
}

export type BoardAttachment = {
    id: string
    display_name: string
    media_type: string
    byte_size: number
    storage_path: string
    sha256: string
    created_at?: string
}

export type BoardLoop = {
    paused?: boolean
    ticks?: number
    session?: string
    running?: boolean
    parent?: string
}

export type BoardStatus = {
    paused?: boolean
    paused_reason?: string
    counts?: Record<string, number>
    wip?: { load?: number; max_load?: number; mode?: string }
    capacity?: { reason?: string }
    needs_tick?: boolean
    reasons?: string[]
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
}

export type BoardSort = { key: string; direction: "asc" | "desc" }
export type BoardSortState = {
    sync: boolean
    active?: BoardSort
    columns: Record<string, BoardSort>
}

export type BoardRule = {
    id: string
    title: string
    text?: string
    severity?: string
    kind?: string
    enforcement?: string
    check?: string
    scope?: string[]
    source?: string
    source_task?: string
    prevention_task?: string
    active?: boolean
}

export type BoardGlossaryTerm = {
    term: string
    definition: string
    aliases?: string[]
    status?: string
}
export type TagFilters = { board: string[]; lanes: Record<string, string[] | undefined> }

export type BoardState = {
    version: number
    phase?: "idle" | "loading" | "ready" | "error"
    directory?: string
    initialized?: boolean
    tasks: BoardTask[]
    status: BoardStatus | null
    loop: BoardLoop | null
    loaded: boolean
    refreshing: boolean
    restarting?: boolean
    fleetMissing: boolean
    filter: string
    tagFilters?: TagFilters
    sort: BoardSortState
    detail: { id: string; task: BoardTask | null; history: string[]; loading: boolean; error: string }
    rules: { open?: boolean; rules: BoardRule[]; loading: boolean; error: string }
    glossary: { open?: boolean; terms: BoardGlossaryTerm[]; loading: boolean; error: string }
    viewMode: "side" | "popup"
    sessionId: string
    placement: "side" | "mobile" | "popup"
    width?: number
    touchTargets?: boolean
    busy?: boolean
    notice?: string
    error?: string
    loadingStage?: string
    displayView?: "list" | "board"
    lane?: string
    collapsed?: string[]
    riskFilter?: boolean
    detailTab?: string
}

export type BoardColumnModel = {
    id: string
    collapsed?: boolean
    totalCount?: number
    laneCountText?: string
    title: string
    tagLabel: string
    sortLabel: string
    direction: string
    hasSort: boolean
    countText: string
    emptyText?: string
    empty: boolean
    loading: boolean
    items: Array<{
        id: string
        title: string
        size?: string
        risk?: string
        riskColor: string
        priority: string
        flags: string
        blocked: string
        tagLine: string
        status?: string
        statusLabel?: string
        statusColor?: string
        statusText?: string
        glyph?: string
        riskTone?: string
        changeRequest?: string
        deps?: string
        tagsLine?: string
        stages?: Array<{ id: string; label: string; value: string; tone: string; color: string }>
        rail?: Array<{ id: string; glyph: string; color: string }>
    }>
}

export type BoardModel = {
    version: string
    placement: "side" | "mobile" | "popup"
    touchTargets: boolean
    compact: boolean
    layout: { columnWidth: number; gap: number; width: number }
    directory: string
    sessionId: string
    phase: string
    missing: boolean
    loaded: boolean
    refreshing: boolean
    restarting: boolean
    busy: boolean
    canAct: boolean
    paused: boolean
    filter: string
    filterActive: boolean
    tagFilters: TagFilters
    tagFilterActive: boolean
    showTagControls: boolean
    boardTagLabel: string
    sync: boolean
    syncLabel: string
    displayView?: "list" | "board"
    lane?: string
    collapsed?: string[]
    riskFilter?: boolean
    detailTab?: string
    listColumns?: BoardColumnModel[]
    boardColumns?: BoardColumnModel[]
    lanes?: Array<{ id: string; key: string; title: string; count: number; label: string; pressed: boolean }>
    archivedLane?: { key: string; label: string }
    loopChipLabel?: string
    readyCount?: number
    filterButtonLabel?: string
    filterDetail?: string
    filterCountText?: string
    sortLabel?: string
    loadLabel?: string
    footerVersion?: string
    loading?: boolean
    empty?: boolean
    noMatch?: boolean
    noticeBar?: { title: string; text: string; actionLabel: string; actionKey: string; disabled: boolean } | null
    viewButtonLabel?: string
    refreshLabel?: string
    actionsLabel?: string
    addLabel?: string
    trackCounts?: string
    viewMode: "side" | "popup"
    viewLabel: string
    viewForced?: boolean
    counts: string
    versionLabel: string
    load: string
    tick: string
    loadingText: string
    error: string
    notice: string
    hasLoop: boolean
    orchestrator: string
    orchestratorLabel: string
    columns: BoardColumnModel[]
    detail: {
        id: string
        loading: boolean
        error: string
        title: string
        statusLine: string
        fullStatusLine?: string
        reviewSummary: string
        ciSummary: string
        mergeSummary: string
        riskColor: string
        riskTone?: string
        statusColor: string
        statusLabel?: string
        glyph?: string
        changeRequest?: string
        stages?: Array<{ id: string; label: string; value: string; tone: string; color: string }>
        nextAction?: { title: string; detail: string; actionLabel: string } | null
        tabs?: Array<{ id: string; label: string; active: boolean }>
        activeTab?: string
        prevId?: string | null
        nextId?: string | null
        canPrev?: boolean
        canNext?: boolean
        metaGroups?: Array<{
            id: string
            title: string
            rows: Array<{ index: number; id?: string; label: string; value: string; linkId?: string }>
        }>
        meta: Array<{ label: string; value: string; linkId: string }>
        sections: Array<{
            key: string
            title: string
            lines: string[]
            links?: Array<{ id: string; title: string; status: string }>
        }>
        trail: Array<{ id: string; title: string; status: string }>
        attachments: Array<{
            id: string
            displayName: string
            mediaType: string
            sizeLabel: string
            storagePath: string
            sha256: string
            byteSize: number
        }>
        canBack: boolean
    } | null
    rules: {
        loading: boolean
        error: string
        empty: boolean
        rules: Array<{
            id: string
            title: string
            meta: string
            severity: string
            kind: string
            enforcement: string
            check: string
            scope: string[]
            scopeLabel: string
            source: string
            sourceTask: string
            preventionTask: string
            active: boolean
            archived: boolean
            text: string
        }>
    } | null
    glossary: {
        loading: boolean
        error: string
        empty: boolean
        terms: Array<{
            term: string
            definition: string
            aliases: string[]
            avoid: string
        }>
    } | null
}

export type BoardAttachmentModel = NonNullable<BoardModel["detail"]>["attachments"][number]

export type PanelFontToken = { size: number; lineHeight: number; weight?: number }
export type PanelInteractionState = {
    surface: string
    border: string
    text: string
    outline?: string
    outlineWidth?: number
    recovery?: string
}
export type PanelDesignTokens = {
    palette: { dark: Record<string, string>; light: Record<string, string> }
    roles: { dark: Record<string, string>; light: Record<string, string> }
    typography: {
        body: PanelFontToken
        meta: PanelFontToken
        header: PanelFontToken
        detailTitle: PanelFontToken
        columnTitle: PanelFontToken
        cardTitle: PanelFontToken
        sectionTitle: PanelFontToken
    }
    type: {
        scale: readonly number[]
        weights: readonly number[]
        lineHeights: Readonly<Record<number, number>>
    }
    spacing: { xs: number; sm: number; md: number; lg: number; xl: number; xxl: number; xxxl: number; xxxxl: number }
    radius: { card: number; control: number; chip: number; overlay: number }
    radiusScale: readonly number[]
    border: { hairline: number }
    column: { minWidth: number; gap: number; pad: number; compactPad: number }
    columnsMinHeight: number
    targets: { desktop: number; touch: number }
    elevation: { card: number; overlay: number }
    interaction: Record<string, PanelInteractionState>
}

export type BoardModelModule = {
    PANEL_DESIGN_TOKENS: PanelDesignTokens
    INTERACTION_STATES?: Record<string, PanelInteractionState>
    EMPTY_DETAIL: BoardState["detail"]
    EMPTY_RULES: BoardState["rules"]
    EMPTY_GLOSSARY: BoardState["glossary"]
    NO_TAG_FILTERS: TagFilters
    CARD_TAG_WIDTH: number
    TASK_ACTION_LABELS: Record<string, string>
    BOARD_COLUMNS: ReadonlyArray<{ id: string; title: string }>
    SORT_CHOICES: ReadonlyArray<{ id: string; label: string; short: string }>
    COLUMN_SORT_CHOICES: Readonly<Record<string, readonly string[]>>
    DEFAULT_SORT: BoardSort
    applyColumnSort(state: BoardSortState, column: string, choice: string, direction?: string): BoardSortState
    attachmentRows(attachments: BoardAttachment[]): string[]
    attachmentSize(bytes: number): string
    availableTaskActions(task?: BoardTask): string[]
    boardModel(state: BoardState, signalVersion: number): BoardModel
    boardTagButtonLabel(filters: TagFilters): string
    cardModel(task: BoardTask): BoardColumnModel["items"][number]
    cardTagLine(task: BoardTask): string
    columnSort(sorts: Record<string, BoardSort> | undefined, column: string): BoardSort | undefined
    columnTagButtonLabel(filters: TagFilters, column: string): string
    columnTasksFor(tasks: BoardTask[], column: string, query: string, filters: TagFilters): BoardTask[]
    compareTasks(left: BoardTask, right: BoardTask, sort: BoardSort): number
    orchestratorId(loop: BoardLoop | null, sessionId: string): string
    orchestratorLabel(loop: BoardLoop | null, sessionId: string, openLabel: string, backLabel: string): string
    displayWidth(value: string): number
    effectiveTags(filters: TagFilters | undefined, column: string): string[]
    parseTagInput(value: string): string[]
    tagChipLine(tags: string[], width: number): string
    tagFilterLabel(filters: TagFilters): string
    tagsMatch(task: BoardTask, wanted: string[]): boolean
    taskTags(task: BoardTask): string[]
    truncate(value: string, width: number): string
    withBoardTagInput(filters: TagFilters, value: string): TagFilters
    withColumnTagInput(filters: TagFilters, column: string, value: string): TagFilters
    withLaneTags(filters: TagFilters, column: string, tags: string[]): TagFilters
    countsLine(status: BoardStatus): string
    defaultDirection(key: string): string
    defaultSortState(): BoardSortState
    deliveryStack(delivery: BoardTask["delivery"]): string
    detailMetaRows(task: BoardTask): Array<[string, string]>
    detailModel(detail: BoardState["detail"], tasks: BoardTask[]): BoardModel["detail"]
    detailSections(
        task: BoardTask,
        tasks: BoardTask[],
    ): Array<{
        key: string
        title: string
        lines: string[]
        links?: Array<{ id: string; title: string; status: string }>
    }>
    detailTrail(
        history: string[],
        current: string,
        tasks: BoardTask[],
    ): Array<{ id: string; title: string; status: string }>
    directionGlyph(direction: string): string
    flipColumnSort(state: BoardSortState, column: string): BoardSortState
    formatWhen(value?: string): string
    glossaryModel(glossary: BoardState["glossary"]): NonNullable<BoardModel["glossary"]>
    initialBoardState(): BoardState
    statusLabel(status: string): string
    statusGlyph(status: string): string
    detailReviewSummary(task: BoardTask): string
    detailNextAction(task: BoardTask | null): { title: string; detail: string; actionLabel: string } | null
    taskStages(task: BoardTask | null): Array<{ id: string; label: string; value: string; tone: string; color: string }>
    taskOrder(state: Partial<BoardState> & { filter?: string }): string[]
    applyBoardSort(state: BoardSortState, choice: string, direction?: string): BoardSortState
    flipBoardSort(state: BoardSortState): BoardSortState
    loadLine(status: BoardStatus): string
    loopRestartToast(
        reply: {
            ok?: boolean
            action?: string
            session?: string
            previous_session?: string
            paused?: boolean
            retirement_failed?: boolean
            error?: string
            next_step?: string
        } | null,
    ): { text: string; variant: "default" | "success" | "error" }
    message(error: unknown): string
    otherDirection(direction: string): string
    preferredView(
        mode: string,
        surface: { narrow: boolean; hasShellTab: boolean },
    ): { mode: "side" | "popup"; forced: boolean }
    riskColor(risk?: string): string
    rulesModel(rules: BoardState["rules"]): NonNullable<BoardModel["rules"]>
    sortChoiceOptions(column?: string): Array<{ id: string; label: string }>
    sortDirectionOptions(): Array<{ id: string; label: string }>
    sortKeyLabel(choice: string): string
    sortKeyShort(choice: string): string
    sortTasks(tasks: BoardTask[], sort?: BoardSort): BoardTask[]
    statusTone(status: string): string
    taskLinkOf(tasks: BoardTask[], id: string): { id: string; title: string; status: string }
    tickLine(status: BoardStatus, loop: BoardLoop | null): string
    toggleSortSync(state: BoardSortState): BoardSortState
    toggledColumnSorts(sorts: Record<string, BoardSort>, column: string): Record<string, BoardSort>
    toggledView(
        mode: string,
        surface: { narrow: boolean; hasShellTab: boolean },
    ): { mode: "side" | "popup"; forced: boolean }
    versionLabel(status: BoardStatus): string
    visibleTasks(tasks: BoardTask[], status: string, filter: string): BoardTask[]
    withColumnSort(sorts: Record<string, BoardSort>, column: string, sort?: BoardSort): Record<string, BoardSort>
}

export type BoardDialogPrompt = { title: string; placeholder?: string; initial?: string }
export type BoardDialogSelect = {
    title: string
    options: Array<{ value: string; label: string }>
    value?: string
}
export type BoardDialogConfirm = {
    title: string
    body?: string
    confirmLabel?: string
    destructive?: boolean
}
export type BoardDialogAlert = { title: string; body?: string }

export type BoardDialogsPort = {
    prompt(options: BoardDialogPrompt): Promise<string | null | undefined> | string | null | undefined
    select(options: BoardDialogSelect): Promise<string | null | undefined> | string | null | undefined
    confirm(options: BoardDialogConfirm): Promise<boolean> | boolean
    alert(options: BoardDialogAlert): Promise<void> | void
}

export type BoardNotifyVariant = "default" | "success" | "warning" | "error"

export type BoardSession = { id: string; directory: string }

export type BoardControllerPorts = {
    shellFactory: (ports?: {
        bridge?: { query?: ShellQueryPort; command?: ShellCommandPort }
        onChange?: (state: ShellState) => void
    }) => ShellController
    model: BoardModelModule
    bridge: {
        query: ShellQueryPort & {
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
        command: ShellCommandPort & {
            restartLoop(root: string, options?: { expectedSession?: string; parent?: string }): Promise<unknown>
            call(root: string, method: string, params?: Record<string, unknown>): Promise<unknown>
        }
    }
    dialogs: BoardDialogsPort
    notify(text: string, variant?: BoardNotifyVariant): void
    tabs: { openSession(sessionId: string): void }
    view: {
        openSide(data: { sessionId: string; directory: string }): void
        openPopup(data: { sessionId: string; directory: string }): void
        closePopup(): void
        panelOpen(): boolean
    }
    taskDialog: {
        open(data: { sessionId: string; directory: string }): void
        close(): void
    }
    surface: {
        availability(sessionId: string): { narrow: boolean; hasShellTab: boolean }
    }
    onChange(state: BoardState): void
}

export type BoardController = {
    state(): BoardState
    refresh(directory: unknown): Promise<BoardState>
    focus(session: BoardSession | null): Promise<BoardState>
    runTick(session?: BoardSession | null): Promise<BoardState>
    togglePause(): Promise<BoardState>
    pauseFleet(): Promise<BoardState>
    resumeFleet(): Promise<BoardState>
    restartLoop(session?: BoardSession | null): Promise<BoardState>
    add(): Promise<BoardState>
    search(): Promise<BoardState>
    setFilter(value: unknown): BoardState
    clearFilter(): BoardState
    chooseBoardTags(): Promise<BoardState>
    chooseColumnTags(column: string): Promise<BoardState>
    chooseSort(column: string): Promise<BoardState>
    flipSort(column: string): BoardState
    toggleSync(): BoardState
    openRules(): Promise<BoardState>
    closeRules(): BoardState
    refreshRules(): Promise<BoardState>
    openGlossary(): Promise<BoardState>
    closeGlossary(): BoardState
    refreshGlossary(): Promise<BoardState>
    addRule(): Promise<BoardState>
    updateRule(rule: BoardRule): Promise<BoardState>
    archiveRule(rule: BoardRule): Promise<BoardState>
    reviewRules(): Promise<BoardState>
    rulesMenu(): Promise<BoardState>
    maintenanceMenu(): Promise<BoardState>
    syncMenu(): Promise<BoardState>
    openTask(id: string): Promise<BoardState>
    openLinkedTask(id: string): Promise<BoardState>
    backDetail(): Promise<BoardState>
    jumpDetail(id: string, index: number): Promise<BoardState>
    refreshDetail(): Promise<BoardState>
    closeDetail(): BoardState
    dismissDetail(): BoardState
    addAttachment(): Promise<BoardState>
    openAttachment(attachment: BoardAttachmentModel): Promise<BoardState>
    removeAttachment(attachment: BoardAttachmentModel): Promise<BoardState>
    taskActions(preset?: string): Promise<BoardState>
    context(): Promise<BoardState>
    fleetActions(): Promise<BoardState>
    openLoop(): BoardState
    openOrchestrator(): BoardState
    openView(session: BoardSession): Promise<BoardState>
    switchView(session: BoardSession | null): Promise<BoardState>
    setDisplayView(mode: unknown): BoardState
    setLane(lane: unknown): BoardState
    toggleGroup(column: unknown): BoardState
    setDetailTab(tab: unknown): BoardState
    filterMenu(): Promise<BoardState>
    sortMenu(): Promise<BoardState>
    showLoad(): Promise<BoardState>
    loopMenu(session?: BoardSession | null): Promise<BoardState>
    stepDetail(direction: unknown): Promise<BoardState>
}

export type BoardControllerModule = {
    createBoardController(ports: BoardControllerPorts): BoardController
}

export type PanelView = {
    renderBoard(ui: FakeUi, view: FakeView, model: BoardModel, handlers: BoardViewHandlers): FakeUiNode | null
    renderTaskDetail(ui: FakeUi, view: FakeView, model: BoardModel, handlers: BoardViewHandlers): FakeUiNode | null
    renderTextDialog(
        ui: FakeUi,
        view: FakeView,
        data: { title?: string; body?: string; touchTargets?: boolean },
        handlers: { close: () => void },
    ): FakeUiNode | null
}

export type BoardViewModule = {
    createView(tokens: PanelDesignTokens): PanelView
}

export type BoardViewHandlers = {
    refresh: () => void
    tick: () => void
    pause: () => void
    resume: () => void
    restartLoop: () => void
    add: () => void
    search: () => void
    clearFilter: () => void
    chooseBoardTags: () => void
    chooseColumnTags: (column: string) => void
    toggleSync: () => void
    chooseSort: (column: string) => void
    flipSort: (column: string) => void
    switchView: () => void
    openTask: (id: string) => void
    openLinkedTask: (id: string) => void
    taskActions: () => void
    fleetActions: () => void
    openRules: () => void
    closeRules: () => void
    refreshRules: () => void
    closeGlossary: () => void
    refreshGlossary: () => void
    addRule: () => void
    updateRule: (rule: { id: string; title?: string; text?: string }) => void
    archiveRule: (rule: { id: string }) => void
    reviewRules: () => void
    closeDetail: () => void
    refreshDetail: () => void
    addAttachment: () => void
    openAttachment: (attachment: BoardAttachmentModel) => void
    removeAttachment: (attachment: BoardAttachmentModel) => void
    backDetail: () => void
    jumpDetail: (id: string, index: number) => void
    openLoop: () => void
    openOrchestrator: () => void
    loopMenu?: () => void
    showLoad?: () => void
    setView?: (mode: "list" | "board") => void
    setLane?: (lane: string) => void
    toggleGroup?: (column: string) => void
    filterMenu?: () => void
    sortMenu?: () => void
    setDetailTab?: (tab: string) => void
    stepDetail?: (direction: "prev" | "next") => void
}

export type HostModule = {
    COMMAND_ID: string
    DIALOG_ID: string
    TASK_DIALOG_ID: string
    TEXT_DIALOG_ID: string
    PANEL_ID: string
    mapResponse(response: {
        ok: boolean
        status: number
        json?: unknown
        text: string
        error?: string
    }): OwnedRpcResponse
    createPsychoscriptHost(
        ctx: PsychoscriptHostContext,
        ui: FakeUi,
        task: {
            spawn(callback: () => unknown): unknown
            delay(seconds: number, callback: () => unknown): unknown
            cancel(handle: unknown): void
        },
        tokens: PanelDesignTokens,
    ): {
        transport: RpcTransport
        dialogs: BoardDialogsPort
        signal: { fire(): void; version(): number }
        spawn(callback: () => unknown): void
        timers: {
            every(callback: () => void, ms: number): { clear(): void }
            once(callback: () => void, ms: number): { clear(): void }
        }
        notify(text: string, variant?: BoardNotifyVariant): void
        routedSession(): RoutedSession | null
        togglePanel(): void
        openSide(data: { sessionId: string; directory: string }): void
        openPopup(data: { sessionId: string; directory: string }): void
        closePopup(): void
        panelOpen(): boolean
        panelShown(): void
        taskDialog: {
            open(data: { sessionId: string; directory: string }): void
            close(): void
        }
        availability(sessionId: string): { narrow: boolean; hasShellTab: boolean }
        openSession(sessionId: string): void
        onRoutedChanged(listener: (session: RoutedSession | null) => void): void
        addPanel(spec: PsychoscriptPanelSpec): unknown
        addCommand(spec: PsychoscriptCommandSpec): unknown
        addDialog(spec: PsychoscriptDialogSpec): unknown
        renderBoard(view: FakeView, model: BoardModel, handlers: BoardViewHandlers): FakeUiNode | null
        renderTaskDetail(view: FakeView, model: BoardModel, handlers: BoardViewHandlers): FakeUiNode | null
    }
}

export type RoutedSession = { id: string; directory: string }

// Mirrors the Desktop 2.6.1 PanelProps contract: width and height are
// measured by the host and passed to the panel renderer.
export type PsychoscriptPanelProps = {
    sessionId: string
    directory: string
    active: boolean
    placement: "side" | "mobile"
    width: number
    height: number
}

export type FakeUiNode = {
    type: string
    props: Record<string, unknown>
    text?: string
    children?: FakeUiNode[]
}

export type FakeUi = {
    col(props: Record<string, unknown>, children: FakeUiNode[]): FakeUiNode
    row(props: Record<string, unknown>, children: FakeUiNode[]): FakeUiNode
    text(text: string, props: Record<string, unknown>): FakeUiNode
    button(props: Record<string, unknown>): FakeUiNode
}

export function createFakeUi(): FakeUi {
    // The real @opencode/ui node constructors return immutable nodes. Freezing
    // the double surfaces any post-construction node mutation as a failure.
    const node = (value: FakeUiNode): FakeUiNode => {
        if (value.children) Object.freeze(value.children)
        Object.freeze(value.props)
        return Object.freeze(value)
    }
    return {
        col: (props, children) => node({ type: "col", props, children }),
        row: (props, children) => node({ type: "row", props, children }),
        text: (text, props) => node({ type: "text", props, text }),
        button: (props) => node({ type: "button", props }),
    }
}

export type FakeView = {
    dark: boolean
    reducedMotion: boolean
    Memo(key: string, version: string | number, build: () => FakeUiNode | null | undefined): FakeUiNode | null
    Handler(callback: (...args: unknown[]) => unknown): (...args: unknown[]) => unknown
}

export function createFakeView(): {
    view: FakeView
    memos: Array<{ key: string; version: string | number }>
    handlerCount: () => number
} {
    const memos: Array<{ key: string; version: string | number }> = []
    let handlers = 0
    return {
        view: {
            dark: true,
            reducedMotion: false,
            Memo(key, version, build) {
                memos.push({ key, version })
                return build() ?? null
            },
            Handler(callback) {
                handlers += 1
                return (...args: unknown[]) => callback(...args)
            },
        },
        memos,
        handlerCount: () => handlers,
    }
}

export type PanelHandlers = {
    refresh: () => void
    tick: () => void
    pause: () => void
    resume: () => void
}

export type PsychoscriptPanelSpec = {
    id: string
    title: string
    description?: string
    icon?: string
    order?: number
    mobile?: { title: string; order: number; kind: "tab" | "menu" | "drawer"; icon?: string; cached?: boolean }
    render(view: FakeView, props: PsychoscriptPanelProps): FakeUiNode | null | undefined
    onFocus?(props: PsychoscriptPanelProps): void
}

export type PsychoscriptCommandSpec = {
    id: string
    title: string
    description?: string
    keywords?: string
    section?: string
    slash?: { name: string }
    requiresSession?: boolean
    run(input?: string): unknown
}

export type FakeHostResponse = {
    ok: boolean
    status: number
    json?: unknown
    text: string
    error?: string
}

export type RpcCallRecord = {
    rpcId: string
    method: string
    input: Record<string, unknown>
    options?: { directory?: string }
}

export type PsychoscriptDialogData = { sessionId?: string; directory?: string; title?: string; body?: string }

export type PsychoscriptDialogProps = {
    data?: PsychoscriptDialogData
}

export type PsychoscriptDialogSize = "normal" | "tall" | "large" | "x-large" | "fullscreen" | "small" | "medium"

export type PsychoscriptDialogSpec = {
    id: string
    title?: string
    size?: PsychoscriptDialogSize
    render(view: FakeView, props: PsychoscriptDialogProps): FakeUiNode | null | undefined
    onDismiss?: () => void
}

export type DisposeReason = "quit" | "reload" | "disable" | "window-close"

export type PsychoscriptHostContext = {
    GetService(name: string): unknown
    CreateSignal(): { Fire(): void; Version(): number }
    Disposing: {
        Connect(listener: (reason: DisposeReason) => void): { Disconnect(): void }
    }
    AddPanel(spec: PsychoscriptPanelSpec): { Withdraw(): void; Refresh(): void }
    AddCommand(spec: PsychoscriptCommandSpec): { Withdraw(): void; Refresh(): void }
    AddDialog(spec: PsychoscriptDialogSpec): { Withdraw(): void; Refresh(): void }
}

export type TabRecord = {
    id?: string
    kind?: string
    title?: string
    server?: string
    directory?: string
    sessionId?: string
    active?: boolean
}

export type DialogCallRecord = {
    kind: "open" | "close" | "prompt" | "select" | "confirm" | "alert"
    id?: string
    data?: unknown
    options?: Record<string, unknown>
}

export type PsychoscriptHostFixture = {
    ctx: PsychoscriptHostContext
    panels: PsychoscriptPanelSpec[]
    commands: PsychoscriptCommandSpec[]
    dialogs: PsychoscriptDialogSpec[]
    rpcCalls: RpcCallRecord[]
    layoutCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }>
    layoutOpenCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }>
    dialogCalls: DialogCallRecord[]
    toastCalls: Array<Record<string, unknown>>
    tabOpenCalls: Array<{ sessionId?: string; focus?: boolean }>
    routedListeners: Array<(session: RoutedSession | null) => void>
    disposeListeners: Array<(reason: DisposeReason) => void>
    contributions: Array<{ Withdraw(): void; Refresh(): void }>
    signalFires: () => number
    setRouted(session: RoutedSession | null): void
    emitRouted(session: RoutedSession | null): void
    emitDisposing(reason?: DisposeReason): void
    setNarrow(narrow: boolean): void
    setTabs(tabs: TabRecord[]): void
}

export class PsychoscriptHostUnavailableError extends Error {
    constructor(message: string) {
        super(message)
        this.name = "PsychoscriptHostUnavailableError"
    }
}

export type HostFixtureOptions = {
    rpc?: (call: RpcCallRecord) => FakeHostResponse | Promise<FakeHostResponse>
    layoutError?: Error
    narrow?: boolean
    tabs?: TabRecord[]
    routed?: RoutedSession | null
    dialog?: {
        prompt?: (options: Record<string, unknown>) => Promise<string | null | undefined> | string | null | undefined
        select?: (options: Record<string, unknown>) => Promise<string | null | undefined> | string | null | undefined
        confirm?: (options: Record<string, unknown>) => Promise<boolean> | boolean
        alert?: (options: Record<string, unknown>) => Promise<void> | void
    }
}

export function defaultRpcOutput(request: { method: string; input: Record<string, unknown> }): unknown {
    if (request.method === "call") {
        const params = (request.input.params ?? {}) as Record<string, unknown>
        switch (request.input.method) {
            case "board_tasks":
                return { result: [] }
            case "status":
                return {
                    result: {
                        paused: false,
                        needs_tick: false,
                        reasons: [],
                        counts: { ready: 0, doing: 0, review: 0, blocked: 0, done: 0 },
                        wip: { load: 0, max_load: 1, mode: "auto" },
                        capacity: { reason: "ok" },
                    },
                }
            case "rules":
                return { result: { rules: [] } }
            case "glossary":
                return { result: { terms: [] } }
            case "show":
                return {
                    result: {
                        id: params.id,
                        title: "Task",
                        status: "ready",
                        priority: 1,
                        size: "S",
                        risk: "low",
                    },
                }
            case "context":
                return { result: { text: "Repository context" } }
            default:
                return { result: { method: request.input.method, params } }
        }
    }
    switch (request.method) {
        case "ping":
            return { ok: true, root: request.input.root, initialized: true }
        case "ensure":
            return {
                ok: true,
                root: request.input.root,
                initialized: true,
                version: "1.0.0",
                protocol: 1,
                restarted: false,
            }
        case "loop":
            return { paused: false, ticks: 3 }
        case "restart_loop":
            return {
                ok: true,
                action: "restarted",
                session: "ses_loop_restart",
                previous_session: "ses_loop",
            }
        case "tick":
            return { started: true, session: "ses_loop" }
        case "pause":
            return { paused: true }
        case "resume":
            return { paused: false }
        default:
            throw new Error(`unexpected RPC method: ${request.method}`)
    }
}

export function createPsychoscriptHostFixture(options: HostFixtureOptions = {}): PsychoscriptHostFixture {
    const panels: PsychoscriptPanelSpec[] = []
    const commands: PsychoscriptCommandSpec[] = []
    const dialogs: PsychoscriptDialogSpec[] = []
    const rpcCalls: RpcCallRecord[] = []
    const layoutCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }> = []
    const layoutOpenCalls: Array<{ panelId: string; options: Record<string, unknown> | undefined }> = []
    const dialogCalls: DialogCallRecord[] = []
    const toastCalls: Array<Record<string, unknown>> = []
    const tabOpenCalls: Array<{ sessionId?: string; focus?: boolean }> = []
    const routedListeners: Array<(session: RoutedSession | null) => void> = []
    const disposeListeners: Array<(reason: DisposeReason) => void> = []
    const contributions: Array<{ Withdraw(): void; Refresh(): void }> = []
    let routed: RoutedSession | null = options.routed ?? null
    let narrow = options.narrow ?? false
    let tabs: TabRecord[] = options.tabs ?? []
    let signalFires = 0

    const services: Record<string, unknown> = {
        Server: {
            async RpcAsync(
                rpcId: string,
                method: string,
                input: Record<string, unknown>,
                requestOptions?: { directory?: string },
            ) {
                const call: RpcCallRecord = { rpcId, method, input, options: requestOptions }
                rpcCalls.push(call)
                if (options.rpc) return await options.rpc(call)
                return {
                    ok: true,
                    status: 200,
                    json: { output: defaultRpcOutput(call) },
                    text: "",
                }
            },
        },
        Layout: {
            TogglePanel(panelId: string, panelOptions?: Record<string, unknown>) {
                layoutCalls.push({ panelId, options: panelOptions })
                if (options.layoutError) throw options.layoutError
            },
            OpenPanel(panelId: string, panelOptions?: Record<string, unknown>) {
                layoutOpenCalls.push({ panelId, options: panelOptions })
                if (options.layoutError) throw options.layoutError
            },
            Narrow() {
                return narrow
            },
        },
        Sessions: {
            Routed() {
                return routed
            },
            RoutedChanged: {
                Connect(listener: (session: RoutedSession | null) => void) {
                    routedListeners.push(listener)
                    return { Disconnect() {} }
                },
            },
        },
        Tabs: {
            List() {
                return tabs
            },
            Open(spec: { sessionId?: string; focus?: boolean }) {
                tabOpenCalls.push(spec)
                return "tab-1"
            },
        },
        Dialog: {
            Open(id: string, data?: unknown) {
                dialogCalls.push({ kind: "open", id, data })
            },
            Close() {
                dialogCalls.push({ kind: "close" })
            },
            async PromptAsync(dialogOptions: Record<string, unknown>) {
                dialogCalls.push({ kind: "prompt", options: dialogOptions })
                return options.dialog?.prompt ? await options.dialog.prompt(dialogOptions) : null
            },
            async SelectAsync(dialogOptions: Record<string, unknown>) {
                dialogCalls.push({ kind: "select", options: dialogOptions })
                return options.dialog?.select ? await options.dialog.select(dialogOptions) : null
            },
            async ConfirmAsync(dialogOptions: Record<string, unknown>) {
                dialogCalls.push({ kind: "confirm", options: dialogOptions })
                return options.dialog?.confirm ? await options.dialog.confirm(dialogOptions) : false
            },
            async AlertAsync(dialogOptions: Record<string, unknown>) {
                dialogCalls.push({ kind: "alert", options: dialogOptions })
                if (options.dialog?.alert) await options.dialog.alert(dialogOptions)
            },
        },
        Toast: {
            Show(spec: Record<string, unknown>) {
                const variant = spec.variant
                if (variant !== undefined && !(typeof variant === "string" && SUPPORTED_TOAST_VARIANTS.has(variant))) {
                    throw new Error(
                        `unsupported Desktop toast variant: ${typeof variant === "string" ? variant : typeof variant}`,
                    )
                }
                toastCalls.push(spec)
                return { Dismiss() {} }
            },
        },
    }

    const ctx: PsychoscriptHostContext = {
        GetService(name) {
            const service = services[name]
            if (!service) throw new Error(`missing host service: ${name}`)
            return service
        },
        CreateSignal() {
            let version = 0
            return {
                Fire() {
                    version += 1
                    signalFires += 1
                },
                Version() {
                    return version
                },
            }
        },
        Disposing: {
            Connect(listener) {
                disposeListeners.push(listener)
                return { Disconnect() {} }
            },
        },
        AddPanel(spec) {
            panels.push(spec)
            const contribution = { Withdraw() {}, Refresh() {} }
            contributions.push(contribution)
            return contribution
        },
        AddCommand(spec) {
            commands.push(spec)
            const contribution = { Withdraw() {}, Refresh() {} }
            contributions.push(contribution)
            return contribution
        },
        AddDialog(spec) {
            dialogs.push(spec)
            const contribution = { Withdraw() {}, Refresh() {} }
            contributions.push(contribution)
            return contribution
        },
    }

    return {
        ctx,
        panels,
        commands,
        dialogs,
        rpcCalls,
        layoutCalls,
        layoutOpenCalls,
        dialogCalls,
        toastCalls,
        tabOpenCalls,
        routedListeners,
        disposeListeners,
        contributions,
        signalFires: () => signalFires,
        setRouted(session) {
            routed = session
        },
        emitRouted(session) {
            routed = session
            for (const listener of routedListeners) listener(session)
        },
        emitDisposing(reason = "reload") {
            for (const listener of disposeListeners) listener(reason)
        },
        setNarrow(value) {
            narrow = value
        },
        setTabs(next) {
            tabs = next
        },
    }
}

// Failure doubles raise the responses the pinned Psychoscript host contract
// allows. The RPC double models a failing server response; the layout double
// models a command whose host service rejects.
export class BoardUiHandlerFailureError extends Error {
    constructor(message: string) {
        super(message)
        this.name = "BoardUiHandlerFailureError"
    }
}

export class BoardUiNodeUnavailableError extends Error {
    constructor(message: string) {
        super(message)
        this.name = "BoardUiNodeUnavailableError"
    }
}

export function failingRpcServer(): FakeHostResponse {
    return { ok: false, status: 503, text: "unavailable", error: "server offline" }
}

export function createFailingRpcHostFixture(): PsychoscriptHostFixture {
    return createPsychoscriptHostFixture({ rpc: failingRpcServer })
}

export function createFailingLayoutHostFixture(): PsychoscriptHostFixture {
    return createPsychoscriptHostFixture({
        layoutError: new PsychoscriptHostUnavailableError("layout service unavailable"),
    })
}

export type FakeTaskHandle = { cancel(): void }

export type FakeDelay = {
    seconds: number
    callback: () => unknown
    cancelled: boolean
    handle: FakeTaskHandle
}

export type FakeTask = {
    task: {
        spawn(callback: () => unknown): FakeTaskHandle
        delay(seconds: number, callback: () => unknown): FakeTaskHandle
        cancel(handle: FakeTaskHandle): void
    }
    queue: Array<() => unknown>
    delays: FakeDelay[]
    runNext(): Promise<unknown>
    runAll(): Promise<void>
    fireDelay(index?: number): unknown
}

export function createFakeTask(): FakeTask {
    const queue: Array<() => unknown> = []
    const delays: FakeDelay[] = []
    const task: FakeTask["task"] = {
        spawn(callback) {
            queue.push(callback)
            return { cancel() {} }
        },
        delay(seconds, callback) {
            const record: FakeDelay = {
                seconds,
                callback,
                cancelled: false,
                handle: { cancel() {} },
            }
            const handle: FakeTaskHandle = {
                cancel() {
                    record.cancelled = true
                },
            }
            record.handle = handle
            delays.push(record)
            return handle
        },
        cancel(handle) {
            handle.cancel()
        },
    }
    return {
        task,
        queue,
        delays,
        async runNext() {
            const callback = queue.shift()
            if (!callback) throw new Error("no queued task")
            return await callback()
        },
        async runAll() {
            while (queue.length > 0) {
                const callback = queue.shift()
                if (callback) await callback()
            }
        },
        fireDelay(index = delays.length - 1) {
            const record = delays[index]
            if (!record) throw new Error("no scheduled delay")
            if (record.cancelled) throw new Error("scheduled delay was cancelled")
            return record.callback()
        },
    }
}

export function findUiNode(node: FakeUiNode | null | undefined, key: string): FakeUiNode | undefined {
    if (!node) return undefined
    if (node.props.key === key) return node
    for (const child of node.children ?? []) {
        const found = findUiNode(child, key)
        if (found) return found
    }
    return undefined
}
