export type Delivery = {
    url?: string
    provider?: string
    pull_request_number?: number
    base_branch?: string
    stack_parent_id?: string
    stack_order?: number
    checks_state?: string
    checks_total?: number
    checks_passing?: number
    checks_failing?: number
    checks_pending?: number
    review_state?: string
    approvals?: number
    changes_requested?: number
    mergeable?: string
    merge_state?: string
    merged?: boolean
    merged_at?: string
    merge_sha?: string
}

export type ReviewRecord = {
    id: number
    at: string
    model_family: string
    model_id?: string
    verdict: string
    summary: string
    findings: string
    session?: string
    head_sha?: string
}

export type VerificationRecord = {
    id: number
    at: string
    status: string
    evidence: string
    session?: string
    head_sha?: string
}

export type TaskEventRecord = {
    id: number
    at: string
    kind: string
    actor?: string
    data?: unknown
}

export type TaskLink = { id: string; title: string; status: string }

export type BoardTask = {
    id: string
    title: string
    status: string
    body?: string
    acceptance?: string
    checkpoint?: string
    tags?: string[]
    touches: string[]
    size: string
    risk: string
    priority: number
    review_count: number
    verify_required: boolean
    owner?: string
    owner_session?: string
    lease_until?: string
    worktree?: string
    branch?: string
    head_sha?: string
    attempts: number
    block_count: number
    blocked_reason?: string
    parent_id?: string
    children?: TaskLink[]
    iteration: number
    created_at: string
    updated_at: string
    completed_at?: string
    started_at?: string
    integrated_at?: string
    archived_at?: string
    deps: string[]
    dependents: string[]
    deps_done: boolean
    approvals: number
    approving_families: string[]
    review_total: number
    verified: boolean
    lease_expired: boolean
    quota_wait?: { role: string; stage: string; since: string; reason: string }
    tdd_phase?: string
    can_finish: boolean
    delivery?: Delivery
    sync_reference?: string
    reviews?: ReviewRecord[]
    verifications?: VerificationRecord[]
    events?: TaskEventRecord[]
}

export type QuotaPlan = {
    generated_at: string
    smart: Array<{ family: string; model: string; status: string; rank?: number }>
    healthy: Array<{ family: string; model: string; status: string; rank?: number }>
    fallback?: { family: string; model: string; status: string; rank?: number }
    degraded: boolean
    reason?: string
    probe_ok: boolean
    probe_error?: string
    cached: boolean
    selected?: Array<{ family: string; model: string; status: string; rank?: number }>
}

export type BoardStatus = {
    root: string
    counts: Record<string, number>
    wip: {
        doing: number
        max: number
        review: number
        load: number
        max_load: number
        mode: string
    }
    capacity?: {
        mode?: string
        max_tasks?: number
        max_load?: number
        load?: number
        hard_block?: boolean
        reason?: string
        processor_count?: number
        tracked_files?: number
    }
    quota?: QuotaPlan
    needs_tick: boolean
    reasons: string[]
    paused?: boolean
    paused_reason?: string | null
    plugin_version?: string
    engine_version?: string
    engine_protocol?: number
    in_flight: Array<{
        id: string
        title: string
        size: string
        owner?: string
        lease_until?: string
    }>
    reviews_pending: Array<{
        id: string
        title: string
        approvals: number
        required: number
        verified: boolean
        verify_required?: boolean
        head_sha?: string
    }>
    delivery_pending: Array<{
        id: string
        title: string
        url?: string
        base_branch?: string
        stack_parent_id?: string
        stack_order?: number
        checks_state?: string
        checks_passing?: number
        checks_total?: number
        checks_pending?: number
        checks_failing?: number
        review_state?: string
        approvals?: number
        changes_requested?: number
        mergeable?: string
        merge_state?: string
    }>
    ready: Array<{
        id: string
        title: string
        priority: number
        size: string
        risk: string
        touches: string[]
        deps: string[]
        claimable: boolean
    }>
    blocked: Array<{ id: string; title: string; reason?: string }>
    done_unintegrated: Array<{ id: string; title: string }>
    expired_leases: string[]
    generated_at: string
}

export type LoopInfo = {
    paused: boolean
    paused_reason?: string | null
    session?: string
    parent?: string
    title?: string
    running?: boolean
    ticks?: number
}

export type LoopState = {
    ticks: number
    last_tick_at?: string
    next_tick_at?: string
    last_reason?: string
    consecutive_failures: number
    context_limit: number
    no_progress_backoff_seconds: number
    phase?: string
    waiting_for?: string
    paused: boolean
    paused_reason?: string | null
}

export type Stats = {
    total: number
    counts: Record<string, number>
    throughput_7d: number
    cycle_time_median_minutes?: number
    review_block_rate: number
    blocked_reasons: Record<string, number>
    active_assumptions: number
    by_risk: Record<string, number>
}

export type ProjectRule = {
    id: string
    title: string
    text: string
    kind: string
    severity: string
    enforcement: string
    check?: string
    scope: string[]
    source: string
    source_task?: string
    prevention_task?: string
    created_at: string
    updated_at: string
    active: boolean
}

export type Postmortem = {
    id: string
    title: string
    summary: string
    impact: string
    root_cause: string
    detection: string
    resolution: string
    prevention: string
    severity: string
    status: string
    source_task?: string
    rule_ids: string[]
    gate_task_ids: string[]
    created_at: string
    updated_at: string
}

export type SyncLinkBook = {
    schema?: number
    links?: Array<{
        task_id: string
        provider: string
        remote_id: string
        remote_number?: string
        remote_url?: string
        remote_column?: string
        status: string
        last_synced_at?: string
    }>
}

export type SyncStatus = {
    config_exists: boolean
    config: {
        schema: number
        enabled: boolean
        provider: string
        mode: string
        board: { owner?: string; repo?: string; number?: number; name?: string; url?: string }
        mapping: Record<string, string>
        import_new: boolean
        export_new: boolean
        close_remote_on_done: boolean
        conflict_policy: string
    }
    state: { schema: number; last_run_at?: string; last_result?: string; conflicts: number }
    link_count: number
    by_status: Record<string, number>
}

export type SyncAction = {
    action: string
    task_id?: string
    remote_id?: string
    title?: string
    reason: string
}

export type SyncPlan = {
    provider: string
    board: {
        provider: string
        exists: boolean
        name?: string
        url?: string
        owner?: string
        repo?: string
        number?: number
        error?: string
        used_issues_fallback: boolean
    }
    enabled: boolean
    discovered: boolean
    mode: string
    remote_count: number
    linked_count: number
    actions: SyncAction[]
    warnings: string[]
    requires_confirmation: boolean
}

export type SyncRunResult = {
    provider: string
    imported: number
    pushed: number
    pulled: number
    conflicts: number
    skipped: number
    actions: SyncAction[]
    warnings: string[]
}

/** Catalog-valid UI log records produced by the GUI and TUI surfaces. */
export type UiLogRecord =
    | { event: "ui.action.invoke"; attrs: { action: string } }
    | { event: "ui.view.open"; attrs: { view: string } }
    | { event: "ui.error"; attrs: { operation: string; code: string } }

/** Normalize a UI action, view, or error token to the catalog's bounded token form. */
export function uiLogToken(value: string, fallback = "unknown"): string {
    const normalized = value
        .toLowerCase()
        .replace(/[^a-z0-9_.:-]+/g, "_")
        .replace(/^[^a-z0-9]+|[^a-z0-9]+$/g, "")
        .slice(0, 64)
    return normalized.length > 0 ? normalized : fallback
}

export function uiActionRecord(action: string): UiLogRecord {
    return { event: "ui.action.invoke", attrs: { action: uiLogToken(action, "action") } }
}

export function uiViewRecord(view: string): UiLogRecord {
    return { event: "ui.view.open", attrs: { view: uiLogToken(view, "view") } }
}

export function uiErrorRecord(operation: string, code: string): UiLogRecord {
    return {
        event: "ui.error",
        attrs: { operation: uiLogToken(operation, "action"), code: uiLogToken(code, "failed") },
    }
}

/**
 * Wrap named methods so each call emits one ui.action.invoke record before
 * delegating. The original target is never mutated and return values, throws,
 * and promises pass through unchanged.
 */
export function withUiActionLogging<T extends object>(
    target: T,
    actions: Readonly<Record<string, string>>,
    emit: (record: UiLogRecord) => void,
): T {
    const wrapped: Record<string, unknown> = { ...(target as Record<string, unknown>) }
    for (const [method, action] of Object.entries(actions)) {
        const original = (target as Record<string, unknown>)[method]
        if (typeof original !== "function") continue
        wrapped[method] = (...args: unknown[]) => {
            emit(uiActionRecord(action))
            return (original as (...input: unknown[]) => unknown).apply(target, args)
        }
    }
    return wrapped as T
}
