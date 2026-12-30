import {
    LOOP_AGENT,
    LOOP_TITLE,
    isCompressionSession,
    settleLoopCandidate,
    type LoopCandidatePort,
    type LoopCandidateSnapshot,
    type LoopSessionCreateInput,
    type LoopSessionCreated,
    type LoopSessionInfo,
} from "./loop-session.ts"

export type LoopDiscoveryState = "found" | "ambiguous" | "parentless" | "pending" | "unknown" | "none"
export type LoopFoundSource = "tracked" | "placement" | "orphan"
export type LoopDiscoveryFailureKind =
    "snapshot" | "tracking" | "lookup" | "placement-lookup" | "list" | "cursor" | "diagnostic"

export interface LoopDiscoveryFailure {
    readonly kind: LoopDiscoveryFailureKind
    readonly message: string
    readonly session?: string
}

export interface LoopSessionPage {
    readonly records: readonly LoopSessionInfo[]
    readonly continuation?: string
}

/** Read-only ports discovery needs. No member may write storage, memory, engine, or host state. */
export interface LoopDiscoveryPorts {
    liveSession(projectRoot: string): string | undefined
    readSessionKey(projectRoot: string): Promise<string | undefined>
    /** Strict host lookup: undefined only for absent or archived sessions; other failures throw. */
    targetSession(sessionID: string): Promise<LoopSessionInfo | undefined>
    listPage(input: { directory: string; archived?: boolean; cursor?: string }): Promise<LoopSessionPage>
    candidates: Pick<LoopCandidatePort, "readCandidate">
}

export interface LoopDiscoveryResult {
    readonly state: LoopDiscoveryState
    readonly session?: string
    readonly info?: LoopSessionInfo
    readonly source?: LoopFoundSource
    /** All matching live Fleet loops, sorted by id. */
    readonly sessions: string[]
    /** All matching live Fleet loops (including a chosen session), sorted by id. */
    readonly loopSessions: string[]
    /** Matching Fleet loops that have no host parent. */
    readonly unparented: string[]
    /** Session ids tracked in memory or persisted storage before fenced filtering. */
    readonly tracked: string[]
    readonly fenced: string[]
    readonly pendingCreate?: string
    readonly candidate?: string | null
    readonly placement?: string | null
    readonly diagnostic?: string
    readonly snapshot: LoopCandidateSnapshot
    readonly failure?: LoopDiscoveryFailure
    readonly error?: string
}

export interface LoopReattachDeps extends Omit<LoopDiscoveryPorts, "candidates"> {
    readonly candidates: LoopCandidatePort
    place(projectRoot: string, sessionID: string): Promise<{ readonly action?: string } | undefined>
    remember(projectRoot: string, sessionID: string): Promise<void>
    retireSession(projectRoot: string, sessionID: string): Promise<void>
    archiveSession(sessionID: string): Promise<void>
    resolveParent(projectRoot: string, parentSessionID?: string): Promise<string | undefined>
    resolveCreate(
        projectRoot: string,
        input: { id: string; generation: number; session: string },
    ): Promise<{ action: string; generation: number }>
    releaseCreate(
        projectRoot: string,
        input: { id: string; generation: number },
    ): Promise<{ action: string; generation: number }>
    logError(message: string): void
}

export interface LoopReconcileInput {
    readonly parentSessionID?: string
    /**
     * Binds reconciliation to the restart target: a session ID permits action
     * only on that Fleet loop, while null allows cleanup of fenced or pending
     * state but never adopts or retires a Fleet loop that surfaces.
     */
    readonly target?: string | null
    /**
     * Pending create id an operator asked to release after restarting the
     * OpenCode host. Reconciliation then only releases that reservation and
     * changes nothing else.
     */
    readonly releasePending?: string
}

export interface LoopReconcileResult {
    readonly state: LoopDiscoveryState | "failed"
    readonly session?: string
    readonly info?: LoopSessionInfo
    readonly source?: LoopFoundSource
    readonly sessions: string[]
    readonly loopSessions: string[]
    readonly pendingCreate?: string
    readonly candidate?: string | null
    readonly generation?: number
    readonly adopted?: boolean
    readonly retired?: readonly LoopRetiredEntry[]
    readonly error?: string
}

export interface LoopRetiredEntry {
    readonly id: string
    readonly info?: LoopSessionInfo
    /** True when the retired entry was the tracked, placed, or sole parentless Fleet loop. */
    readonly current: boolean
}

export interface LoopReplacementCheckInput {
    readonly replaced?: string
    /** True when the replacement target was already retired during reconciliation. */
    readonly retired?: boolean
}

export interface LoopReplacementCheckResult {
    readonly ok: boolean
    readonly error?: string
    /** Latest discovery state observed by the replacement check. */
    readonly state: LoopDiscoveryState
    /** Live Fleet loop named by the latest discovery, when one was observed. */
    readonly session?: string
    readonly sessions: string[]
}

export interface LoopDiscoveryPort {
    discover(projectRoot: string): Promise<LoopDiscoveryResult>
}

export interface LoopReattachPort extends LoopDiscoveryPort {
    reconcile(projectRoot: string, input?: LoopReconcileInput): Promise<LoopReconcileResult>
    checkReplacement(projectRoot: string, input?: LoopReplacementCheckInput): Promise<LoopReplacementCheckResult>
}

function message(error: unknown): string {
    return error instanceof Error ? error.message : String(error)
}

function nonEmpty(value: unknown): string | undefined {
    return typeof value === "string" && value.length > 0 ? value : undefined
}

const LOOP_CREATE_REFUSAL_TAGS = new Set(["InvalidRequestError", "SessionNotFoundError", "UnauthorizedError"])

/**
 * True only for the explicit installed-host refusal allowlist: these tags
 * prove the create request was refused before a session existed. Discovery,
 * transport timeouts, aborts, and unknown errors retain the pending
 * reservation rather than assuming no session was created.
 */
export function isLoopCreateRefusal(error: unknown): boolean {
    if (typeof error !== "object" || error === null || !("_tag" in error)) return false
    const tag = (error as { readonly _tag?: unknown })._tag
    return typeof tag === "string" && LOOP_CREATE_REFUSAL_TAGS.has(tag)
}

export interface LoopCreateResolutionDeps {
    readCandidate(projectRoot: string): Promise<LoopCandidateSnapshot>
    resolveCreate(
        projectRoot: string,
        input: { id: string; generation: number; session: string },
    ): Promise<{ action: string; generation: number }>
}

/**
 * Resolve a freshly created host session against the reserved pending create.
 * A stale generation is re-read and retried once only while the same pending id
 * remains; a changed id or a second stale reply fails closed so no second create
 * is ever admitted.
 */
export async function resolveCreatedLoopSession(
    projectRoot: string,
    input: { readonly id: string; readonly generation: number; readonly session: string },
    deps: LoopCreateResolutionDeps,
): Promise<{ readonly ok: true; readonly generation: number } | { readonly ok: false; readonly error: string }> {
    let snapshot: LoopCandidateSnapshot = { candidate: null, placement: null, generation: input.generation }
    for (let attempt = 0; attempt < 2; attempt += 1) {
        let reply: { action: string; generation: number }
        try {
            reply = await deps.resolveCreate(projectRoot, {
                id: input.id,
                generation: snapshot.generation,
                session: input.session,
            })
        } catch (error) {
            return {
                ok: false,
                error:
                    `The created Fleet loop ${input.session} could not be recorded in the engine: ` +
                    `${message(error)}; the session is left for adoption.`,
            }
        }
        if (reply.action === "resolved") return { ok: true, generation: reply.generation }
        if (reply.action !== "stale") {
            return {
                ok: false,
                error:
                    `The created Fleet loop ${input.session} could not be resolved ` +
                    `(${reply.action}); the session is left for adoption.`,
            }
        }
        if (attempt === 1) break
        try {
            snapshot = await deps.readCandidate(projectRoot)
        } catch (error) {
            return {
                ok: false,
                error:
                    `The created Fleet loop ${input.session} could not be re-read after a stale resolve: ` +
                    `${message(error)}; the session is left for adoption.`,
            }
        }
        if (nonEmpty(snapshot.pending_create) !== input.id) {
            return {
                ok: false,
                error:
                    `The pending Fleet loop create changed to ${nonEmpty(snapshot.pending_create) ?? "none"} ` +
                    `after a stale resolve for ${input.id}; the created session ${input.session} is left for adoption.`,
            }
        }
    }
    return {
        ok: false,
        error:
            `The pending Fleet loop create ${input.id} remained stale after a retry; ` +
            `the created session ${input.session} is left for adoption.`,
    }
}

export class LoopPlacementError extends Error {}

export interface LoopPlacementPorts {
    place(projectRoot: string, sessionID: string): Promise<{ readonly action?: string } | undefined>
}

/** Require the engine's explicit `placed` acknowledgement before any tracking or cleanup write. */
export async function requireLoopPlacement(
    projectRoot: string,
    sessionID: string,
    deps: LoopPlacementPorts,
): Promise<void> {
    let reply: { readonly action?: string } | undefined
    try {
        reply = await deps.place(projectRoot, sessionID)
    } catch (error) {
        throw new LoopPlacementError(`the engine did not record the Fleet loop placement (${message(error)})`, {
            cause: error,
        })
    }
    if (reply?.action !== "placed") {
        throw new LoopPlacementError(
            `the engine did not record the Fleet loop placement (${reply?.action ?? "no reply"})`,
        )
    }
}

export interface LoopPlaceThenTrackDeps extends LoopPlacementPorts {
    track(projectRoot: string, sessionID: string): Promise<void>
}

/** Strict replacement order: the engine must acknowledge placement before tracking is recorded. */
export async function placeThenTrackLoopSession(
    projectRoot: string,
    sessionID: string,
    deps: LoopPlaceThenTrackDeps,
): Promise<void> {
    await requireLoopPlacement(projectRoot, sessionID, deps)
    await deps.track(projectRoot, sessionID)
}

/** A create the Fleet refused itself; the message already names the blocker. */
export class LoopCreateBlockedError extends Error {}

export interface LoopCreateAdmissionDeps {
    discover(projectRoot: string): Promise<LoopDiscoveryResult>
}

/** Read-only create admission: only an observed empty lifecycle may reserve a new create. */
export async function admitLoopCreate(projectRoot: string, deps: LoopCreateAdmissionDeps): Promise<number> {
    const discovery = await deps.discover(projectRoot)
    if (discovery.state === "none") return discovery.snapshot.generation
    if (discovery.state === "found") {
        throw new LoopCreateBlockedError(
            `A live Fleet loop already exists for this project (${String(discovery.session)}); ` +
                "archive it before creating another.",
        )
    }
    if (discovery.state === "pending") {
        throw new LoopCreateBlockedError(
            `A previous Fleet loop create is still unresolved (${String(discovery.pendingCreate)}); ` +
                "no second Fleet loop was created.",
        )
    }
    throw new LoopCreateBlockedError(String(discovery.error))
}

export interface LoopCreateDeps {
    readonly discovery: LoopDiscoveryPort
    readonly candidates: Pick<LoopCandidatePort, "readCandidate">
    newID(): string
    createSession(input: LoopSessionCreateInput): Promise<LoopSessionCreated>
    reserveCreate(
        projectRoot: string,
        input: { id: string; owner: string; generation: number },
    ): Promise<{ action: string; generation: number }>
    releaseCreate(
        projectRoot: string,
        input: { id: string; generation: number },
    ): Promise<{ action: string; generation: number }>
    resolveCreate(
        projectRoot: string,
        input: { id: string; generation: number; session: string },
    ): Promise<{ action: string; generation: number }>
}

export interface LoopCreatePort {
    create(input: LoopSessionCreateInput, projectRoot: string, owner: string): Promise<LoopSessionCreated>
}

/**
 * Fenced host create: admit only over an empty discovery, reserve an id before
 * the host create, release only on an allowlisted refusal, and resolve the
 * created session against the pending reservation before returning it.
 */
export function createLoopCreate(deps: LoopCreateDeps): LoopCreatePort {
    return {
        create: async (input, projectRoot, owner) => {
            const generation = await admitLoopCreate(projectRoot, deps.discovery)
            const id = deps.newID()
            const reserved = await deps.reserveCreate(projectRoot, { id, owner, generation })
            if (reserved.action === "pending") {
                throw new LoopCreateBlockedError(
                    "A previous Fleet loop create is still unresolved; no second Fleet loop was created.",
                )
            }
            if (reserved.action !== "reserved") {
                throw new LoopCreateBlockedError(
                    "The Fleet loop lease or lifecycle changed before the create reservation; no Fleet loop was created. " +
                        "Retry once the current loop operation finishes.",
                )
            }
            let created: LoopSessionCreated
            try {
                created = await deps.createSession(input)
            } catch (error) {
                if (isLoopCreateRefusal(error)) {
                    await deps.releaseCreate(projectRoot, { id, generation: reserved.generation })
                }
                throw error
            }
            const resolved = await resolveCreatedLoopSession(
                projectRoot,
                { id, generation: reserved.generation, session: created.id },
                {
                    readCandidate: (root) => deps.candidates.readCandidate(root),
                    resolveCreate: (root, input) => deps.resolveCreate(root, input),
                },
            )
            if (!resolved.ok) throw new LoopCreateBlockedError(resolved.error)
            return created
        },
    }
}

function failureText(failure: LoopDiscoveryFailure): string {
    const subject = failure.session ? ` ${failure.session}` : ""
    switch (failure.kind) {
        case "snapshot":
            return (
                "The Fleet loop cannot verify that no other Fleet loop is live for this project before creating one: " +
                `${failure.message}. No Fleet loop was created; retry once the engine is reachable.`
            )
        case "placement-lookup":
            return (
                "The Fleet loop cannot verify the existing loop placement before creating another: " +
                `${failure.message}. No Fleet loop was created; retry once the host session lookup succeeds.`
            )
        case "lookup":
            return (
                `The Fleet loop cannot verify an existing Fleet loop${subject} before creating another: ` +
                `${failure.message}. No Fleet loop was created; retry once the host session lookup succeeds.`
            )
        case "tracking":
            return (
                "The Fleet loop cannot read its session tracking before creating one: " +
                `${failure.message}. No Fleet loop was created; retry once storage is reachable.`
            )
        case "list":
            return (
                "The Fleet loop cannot list sessions for this project before creating one: " +
                `${failure.message}. No Fleet loop was created; retry once the host session list succeeds.`
            )
        case "cursor":
            return (
                "The Fleet loop cannot list sessions for this project before creating one: " +
                "the host session list repeated a continuation cursor. " +
                "No Fleet loop was created; retry once the host session list succeeds."
            )
        case "diagnostic":
            return (
                "The Fleet loop cannot verify its lifecycle state before creating one: " +
                `${failure.message}. No Fleet loop was created; repair the engine lifecycle file and retry.`
            )
    }
}

function ambiguousError(ids: readonly string[]): string {
    return `Several Fleet loops exist for this project (${ids.join(", ")}); archive the extra Fleet loops before retrying.`
}

function parentlessError(ids: readonly string[], all: readonly string[], pending?: string): string {
    const pendingGuidance = pending
        ? ` A previous Fleet loop create is still pending (${pending}); wait for it to finish or archive that Fleet loop before retrying.`
        : ""
    if (all.length > 1) return `${ambiguousError(all)}${pendingGuidance}`
    return (
        `The Fleet loop must be a subagent of a foreground fleet agent session (${ids.join(", ")}).` +
        `${pendingGuidance} Archive that Fleet loop or open a foreground fleet agent session; then the next eligible automatic tick or /fleet run proceeds.`
    )
}

export function pendingCreateError(pending: string): string {
    return (
        `A previous Fleet loop create is still pending (${pending}); no second Fleet loop was created. ` +
        "A Fleet loop that the host creates late is adopted automatically. If none appears, restart the OpenCode host, " +
        `then run fleet_loop_restart with release_pending_create "${pending}" and confirm_host_restarted true.`
    )
}

/**
 * Why an operator-confirmed release of `pending` must not run. Only a complete,
 * empty discovery that still shows exactly that reservation allows it.
 */
export function pendingReleaseRefusal(discovery: LoopDiscoveryResult, pending: string): string | undefined {
    if (discovery.state === "pending" && discovery.pendingCreate === pending) return undefined
    if (discovery.state === "pending") {
        return `The pending Fleet loop create is ${String(discovery.pendingCreate)}, not ${pending}; nothing was released.`
    }
    if (discovery.error) return `${discovery.error} Nothing was released.`
    return `A Fleet loop is live (${discovery.sessions.join(", ")}); nothing was released. The next eligible automatic tick or /fleet run adopts it.`
}

function baseResult(snapshot: LoopCandidateSnapshot, extra: Partial<LoopDiscoveryResult>): LoopDiscoveryResult {
    const fenced = [...(snapshot.fenced ?? [])]
    const pendingCreate = nonEmpty(snapshot.pending_create)
    const diagnostic = nonEmpty(snapshot.diagnostic)
    return {
        state: "none",
        sessions: [],
        loopSessions: [],
        unparented: [],
        tracked: [],
        fenced,
        candidate: snapshot.candidate ?? null,
        placement: snapshot.placement ?? null,
        snapshot,
        ...(pendingCreate ? { pendingCreate } : {}),
        ...(diagnostic ? { diagnostic } : {}),
        ...extra,
    }
}

function unknownResult(
    snapshot: LoopCandidateSnapshot,
    failure: LoopDiscoveryFailure,
    known: readonly string[] = [],
): LoopDiscoveryResult {
    const ids = [...new Set(known)].sort()
    return baseResult(snapshot, {
        state: "unknown",
        sessions: ids,
        loopSessions: ids,
        failure,
        error: failureText(failure),
    })
}

interface FoundLoopEntry {
    readonly info: LoopSessionInfo
    readonly source: LoopFoundSource
}

interface DiscoveryContext {
    readonly projectRoot: string
    readonly deps: LoopDiscoveryPorts
    readonly snapshot: LoopCandidateSnapshot
    readonly fenced: ReadonlySet<string>
    readonly found: Map<string, FoundLoopEntry>
    readonly checked: Map<string, LoopSessionInfo | undefined>
    readonly known: () => string[]
}

type LookupOutcome =
    | { readonly ok: true; readonly info?: LoopSessionInfo }
    | { readonly ok: false; readonly result: LoopDiscoveryResult }
type DiscoveryStep =
    | { readonly ok: true; readonly snapshot: LoopCandidateSnapshot }
    | { readonly ok: false; readonly result: LoopDiscoveryResult }
type ReconcileStep =
    | { readonly kind: "continue"; readonly discovery: LoopDiscoveryResult }
    | { readonly kind: "return"; readonly result: LoopReconcileResult }

async function readLifecycleSnapshot(projectRoot: string, deps: LoopDiscoveryPorts): Promise<DiscoveryStep> {
    try {
        const snapshot = await deps.candidates.readCandidate(projectRoot)
        if (nonEmpty(snapshot.diagnostic)) {
            return {
                ok: false,
                result: unknownResult(snapshot, { kind: "diagnostic", message: String(snapshot.diagnostic) }),
            }
        }
        return { ok: true, snapshot }
    } catch (error) {
        return { ok: false, result: unknownResult(snapFallback(), { kind: "snapshot", message: message(error) }) }
    }
}

async function readTracking(
    projectRoot: string,
    deps: LoopDiscoveryPorts,
    snapshot: LoopCandidateSnapshot,
): Promise<
    | { readonly ok: true; readonly live?: string; readonly stored?: string }
    | { readonly ok: false; readonly result: LoopDiscoveryResult }
> {
    try {
        const live = deps.liveSession(projectRoot)
        const stored = await deps.readSessionKey(projectRoot)
        return { ok: true, live, stored }
    } catch (error) {
        return { ok: false, result: unknownResult(snapshot, { kind: "tracking", message: message(error) }) }
    }
}

function uniqueSessionIDs(live: string | undefined, stored: string | undefined): string[] {
    return [...new Set([live, stored].filter((id): id is string => typeof id === "string" && id.length > 0))]
}

async function lookupSession(
    ctx: DiscoveryContext,
    sessionID: string,
    kind: "lookup" | "placement-lookup",
): Promise<LookupOutcome> {
    if (ctx.checked.has(sessionID)) return { ok: true, info: ctx.checked.get(sessionID) }
    try {
        const info = await ctx.deps.targetSession(sessionID)
        ctx.checked.set(sessionID, info)
        return { ok: true, info }
    } catch (error) {
        return {
            ok: false,
            result: unknownResult(ctx.snapshot, { kind, message: message(error), session: sessionID }, ctx.known()),
        }
    }
}

async function collectTracked(
    ctx: DiscoveryContext,
    tracked: readonly string[],
): Promise<LoopDiscoveryResult | undefined> {
    for (const sessionID of tracked) {
        if (ctx.fenced.has(sessionID)) continue
        const looked = await lookupSession(ctx, sessionID, "lookup")
        if (!looked.ok) return looked.result
        const info = looked.info
        if (!info || isCompressionSession(info) || info.location?.directory !== ctx.projectRoot) continue
        ctx.found.set(sessionID, { info, source: "tracked" })
    }
    return undefined
}

async function collectPlacement(
    ctx: DiscoveryContext,
    placement: string | undefined,
): Promise<LoopDiscoveryResult | undefined> {
    if (!placement || ctx.fenced.has(placement) || ctx.found.has(placement)) return undefined
    const looked = await lookupSession(ctx, placement, "placement-lookup")
    if (!looked.ok) return looked.result
    const info = looked.info
    if (info && info.location?.directory === ctx.projectRoot && !isCompressionSession(info)) {
        ctx.found.set(placement, { info, source: "placement" })
    }
    return undefined
}

function addListedRecords(ctx: DiscoveryContext, records: readonly LoopSessionInfo[]): void {
    for (const info of records) {
        if (info.time?.archived) continue
        if (info.location?.directory !== ctx.projectRoot) continue
        if (isCompressionSession(info)) continue
        if (info.agent !== LOOP_AGENT && info.title !== LOOP_TITLE) continue
        if (ctx.fenced.has(info.id)) continue
        if (!ctx.found.has(info.id)) ctx.found.set(info.id, { info, source: "orphan" })
    }
}

async function collectListed(ctx: DiscoveryContext): Promise<LoopDiscoveryResult | undefined> {
    const seenContinuations = new Set<string>()
    let cursor: string | undefined
    for (;;) {
        let page: LoopSessionPage
        try {
            page = await ctx.deps.listPage({
                directory: ctx.projectRoot,
                archived: false,
                ...(cursor === undefined ? {} : { cursor }),
            })
        } catch (error) {
            return unknownResult(ctx.snapshot, { kind: "list", message: message(error) }, ctx.known())
        }
        addListedRecords(ctx, page.records)
        const continuation = page.continuation
        if (continuation === undefined) return undefined
        if (seenContinuations.has(continuation)) {
            return unknownResult(ctx.snapshot, { kind: "cursor", message: "repeated continuation" }, ctx.known())
        }
        seenContinuations.add(continuation)
        cursor = continuation
    }
}

function classifyDiscovery(
    ctx: DiscoveryContext,
    tracked: readonly string[],
    placement: string | undefined,
): LoopDiscoveryResult {
    const entries = [...ctx.found.entries()].sort(([left], [right]) => left.localeCompare(right))
    const ids = entries.map(([id]) => id)
    const unparented = entries.filter(([, entry]) => !entry.info.parentID).map(([id]) => id)
    const foundResult = (id: string, source: LoopFoundSource, info: LoopSessionInfo): LoopDiscoveryResult =>
        baseResult(ctx.snapshot, {
            state: "found",
            session: id,
            info,
            source,
            sessions: ids,
            loopSessions: ids,
            unparented,
            tracked: [...tracked],
        })
    const pendingCreate = nonEmpty(ctx.snapshot.pending_create)
    const parentlessResult = (id: string, info: LoopSessionInfo): LoopDiscoveryResult =>
        baseResult(ctx.snapshot, {
            state: "parentless",
            session: id,
            info,
            sessions: ids,
            loopSessions: ids,
            unparented,
            tracked: [...tracked],
            error: parentlessError(unparented, ids, pendingCreate),
        })
    for (const sessionID of tracked) {
        const entry = ctx.found.get(sessionID)
        if (!entry) continue
        if (entry.info.parentID) return foundResult(sessionID, "tracked", entry.info)
        return parentlessResult(sessionID, entry.info)
    }
    if (placement) {
        const entry = ctx.found.get(placement)
        if (entry) {
            if (entry.info.parentID) return foundResult(placement, "placement", entry.info)
            return parentlessResult(placement, entry.info)
        }
    }
    if (ids.length === 0) {
        return baseResult(ctx.snapshot, {
            state: pendingCreate ? "pending" : "none",
            sessions: [],
            loopSessions: [],
            tracked: [...tracked],
            ...(pendingCreate ? { error: pendingCreateError(pendingCreate) } : {}),
        })
    }
    if (ids.length === 1) {
        const [only, entry] = entries[0]
        if (entry.info.parentID) return foundResult(only, "orphan", entry.info)
        return parentlessResult(only, entry.info)
    }
    return baseResult(ctx.snapshot, {
        state: "ambiguous",
        sessions: ids,
        loopSessions: ids,
        unparented,
        tracked: [...tracked],
        error: ambiguousError(ids),
    })
}

/** Read-only discovery over tracking, the persisted lifecycle, strict host lookups, and host pages. */
export async function discoverLoopSession(projectRoot: string, deps: LoopDiscoveryPorts): Promise<LoopDiscoveryResult> {
    const snapshotRead = await readLifecycleSnapshot(projectRoot, deps)
    if (!snapshotRead.ok) return snapshotRead.result
    const snapshot = snapshotRead.snapshot
    const tracking = await readTracking(projectRoot, deps, snapshot)
    if (!tracking.ok) return tracking.result
    const fenced = new Set(baseResult(snapshot, {}).fenced)
    const tracked = uniqueSessionIDs(tracking.live, tracking.stored)
    const found = new Map<string, FoundLoopEntry>()
    const checked = new Map<string, LoopSessionInfo | undefined>()
    const ctx: DiscoveryContext = {
        projectRoot,
        deps,
        snapshot,
        fenced,
        found,
        checked,
        known: () => [...found.keys()].sort(),
    }
    const trackedFailure = await collectTracked(ctx, tracked)
    if (trackedFailure) return trackedFailure
    const placement = nonEmpty(snapshot.placement)
    const placementFailure = await collectPlacement(ctx, placement)
    if (placementFailure) return placementFailure
    const listFailure = await collectListed(ctx)
    if (listFailure) return listFailure
    return classifyDiscovery(ctx, tracked, placement)
}

function snapFallback(): LoopCandidateSnapshot {
    return { candidate: null, placement: null, generation: 0 }
}

function reconcileFrom(discovery: LoopDiscoveryResult, extra: Partial<LoopReconcileResult> = {}): LoopReconcileResult {
    return {
        state: discovery.state,
        sessions: discovery.sessions,
        loopSessions: discovery.loopSessions,
        ...(discovery.session ? { session: discovery.session } : {}),
        ...(discovery.info ? { info: discovery.info } : {}),
        ...(discovery.source ? { source: discovery.source } : {}),
        ...(discovery.pendingCreate ? { pendingCreate: discovery.pendingCreate } : {}),
        ...(discovery.error ? { error: discovery.error } : {}),
        candidate: discovery.candidate ?? null,
        generation: discovery.snapshot.generation,
        ...extra,
    }
}

function failedFrom(
    discovery: LoopDiscoveryResult,
    error: string,
    retired: readonly LoopRetiredEntry[] = [],
): LoopReconcileResult {
    return {
        state: "failed",
        sessions: discovery.sessions,
        loopSessions: discovery.loopSessions,
        ...(discovery.pendingCreate ? { pendingCreate: discovery.pendingCreate } : {}),
        candidate: discovery.candidate ?? null,
        generation: discovery.snapshot.generation,
        ...(retired.length > 0 ? { retired } : {}),
        error,
    }
}

async function resolvePendingCreate(
    projectRoot: string,
    pending: string,
    sessionID: string,
    initial: LoopCandidateSnapshot,
    deps: LoopReattachDeps,
): Promise<{ ok: true } | { ok: false; error: string }> {
    let snapshot = initial
    const pendingOf = (value: LoopCandidateSnapshot) => nonEmpty(value.pending_create)
    for (let attempt = 0; attempt < 2; attempt += 1) {
        let reply: { action: string; generation: number }
        try {
            reply = await deps.resolveCreate(projectRoot, {
                id: pending,
                generation: snapshot.generation,
                session: sessionID,
            })
        } catch (error) {
            return {
                ok: false,
                error:
                    `The pending Fleet loop create ${pending} could not be resolved with session ${sessionID}: ` +
                    `${message(error)}; no second Fleet loop was created.`,
            }
        }
        if (reply.action === "resolved") return { ok: true }
        if (reply.action !== "stale") {
            return {
                ok: false,
                error:
                    `The pending Fleet loop create ${pending} could not be resolved with session ${sessionID} ` +
                    `(${reply.action}); no second Fleet loop was created.`,
            }
        }
        if (attempt === 1) break
        try {
            snapshot = await deps.candidates.readCandidate(projectRoot)
        } catch (error) {
            return {
                ok: false,
                error:
                    `The pending Fleet loop create ${pending} could not be re-read after a stale resolve: ` +
                    `${message(error)}; no second Fleet loop was created.`,
            }
        }
        if (pendingOf(snapshot) !== pending) {
            return {
                ok: false,
                error:
                    `The pending Fleet loop create changed to ${pendingOf(snapshot) ?? "none"} after a stale resolve ` +
                    `for ${pending}; no second Fleet loop was created.`,
            }
        }
    }
    return {
        ok: false,
        error:
            `The pending Fleet loop create ${pending} remained stale after a retry and could not be resolved ` +
            `with session ${sessionID}; no second Fleet loop was created.`,
    }
}

export function createLoopDiscovery(deps: LoopDiscoveryPorts): LoopDiscoveryPort {
    return {
        discover: async (projectRoot) => await discoverLoopSession(projectRoot, deps),
    }
}

function replacementObservation(
    discovery: LoopDiscoveryResult,
): Pick<LoopReplacementCheckResult, "state" | "session" | "sessions"> {
    return {
        state: discovery.state,
        ...(discovery.session ? { session: discovery.session } : {}),
        sessions: discovery.loopSessions,
    }
}

export function createLoopReattach(deps: LoopReattachDeps): LoopReattachPort {
    const settle = async (projectRoot: string) =>
        await settleLoopCandidate(projectRoot, {
            candidates: deps.candidates,
            liveSession: (root) => deps.liveSession(root),
            readSessionKey: (root) => deps.readSessionKey(root),
            sessionInfo: (sessionID) => deps.targetSession(sessionID),
            targetSession: (sessionID) => deps.targetSession(sessionID),
            archiveSession: (sessionID) => deps.archiveSession(sessionID),
            logError: (message) => {
                deps.logError(message)
            },
        })

    const observe = async (projectRoot: string): Promise<LoopDiscoveryResult> =>
        await discoverLoopSession(projectRoot, deps)

    const retireFenced = async (
        projectRoot: string,
        initial: LoopDiscoveryResult,
        retired: LoopRetiredEntry[],
    ): Promise<ReconcileStep> => {
        let retiredFenced = false
        for (const sessionID of initial.fenced) {
            let info: LoopSessionInfo | undefined
            try {
                info = await deps.targetSession(sessionID)
            } catch (error) {
                return {
                    kind: "return",
                    result: failedFrom(
                        initial,
                        `The Fleet loop cannot verify fenced session ${sessionID}: ${message(error)}` +
                            (retired.length === 0 ? "; no Fleet loop was changed." : "."),
                        retired,
                    ),
                }
            }
            if (!info || info.location?.directory !== projectRoot || isCompressionSession(info)) continue
            try {
                await deps.retireSession(projectRoot, sessionID)
                retired.push({
                    id: sessionID,
                    info,
                    current: initial.tracked.includes(sessionID) || initial.placement === sessionID,
                })
                retiredFenced = true
            } catch (error) {
                return {
                    kind: "return",
                    result: failedFrom(
                        initial,
                        `Fleet loop ${sessionID} could not be retired: ${message(error)}`,
                        retired,
                    ),
                }
            }
        }
        if (!retiredFenced) return { kind: "continue", discovery: initial }
        const discovery = await observe(projectRoot)
        if (discovery.state === "unknown" || discovery.state === "ambiguous") {
            return { kind: "return", result: reconcileFrom(discovery, { retired }) }
        }
        return { kind: "continue", discovery }
    }

    const retireParentless = async (
        projectRoot: string,
        discovery: LoopDiscoveryResult,
        input: LoopReconcileInput,
        retired: LoopRetiredEntry[],
    ): Promise<ReconcileStep> => {
        const soleLive =
            discovery.loopSessions.length === 1 &&
            discovery.unparented.length === 1 &&
            discovery.session === discovery.unparented[0]
        if (!soleLive || discovery.pendingCreate !== undefined || nonEmpty(discovery.snapshot.pending_create)) {
            return { kind: "continue", discovery }
        }
        let parent: string | undefined
        try {
            parent = await deps.resolveParent(projectRoot, input.parentSessionID)
        } catch (error) {
            return {
                kind: "return",
                result: failedFrom(
                    discovery,
                    `The Fleet loop could not resolve a parent for its parentless session: ${message(error)}`,
                    retired,
                ),
            }
        }
        if (!parent) {
            return { kind: "return", result: reconcileFrom(discovery, { retired }) }
        }
        const sessionID = discovery.unparented[0]
        try {
            await deps.retireSession(projectRoot, sessionID)
            retired.push({ id: sessionID, info: discovery.info, current: true })
        } catch (error) {
            return {
                kind: "return",
                result: failedFrom(
                    discovery,
                    `Fleet loop ${sessionID} could not be retired: ${message(error)}`,
                    retired,
                ),
            }
        }
        const next = await observe(projectRoot)
        if (next.state === "unknown" || next.state === "ambiguous" || next.state === "parentless") {
            return { kind: "return", result: reconcileFrom(next, { retired }) }
        }
        return { kind: "continue", discovery: next }
    }

    const adoptFound = async (
        projectRoot: string,
        discovery: LoopDiscoveryResult,
        retired: readonly LoopRetiredEntry[],
    ): Promise<LoopReconcileResult> => {
        const sessionID = String(discovery.session)
        const withRetired = retired.length > 0 ? { retired } : {}
        const needsAdopt =
            deps.liveSession(projectRoot) !== sessionID ||
            discovery.placement !== sessionID ||
            discovery.pendingCreate !== undefined
        if (!needsAdopt) return reconcileFrom(discovery, withRetired)
        try {
            await requireLoopPlacement(projectRoot, sessionID, deps)
            await deps.remember(projectRoot, sessionID)
            const fresh = await deps.candidates.readCandidate(projectRoot)
            if (nonEmpty(fresh.diagnostic)) {
                return failedFrom(
                    discovery,
                    `The Fleet loop cannot verify its lifecycle state after adopting session ${sessionID}: ` +
                        `${String(fresh.diagnostic)}.`,
                    retired,
                )
            }
            const pending = nonEmpty(fresh.pending_create)
            if (pending) {
                const resolved = await resolvePendingCreate(projectRoot, pending, sessionID, fresh, deps)
                if (!resolved.ok) return failedFrom(discovery, resolved.error, retired)
            }
            const outcome = await settle(projectRoot)
            if (outcome.action === "retained" || outcome.action === "stale") {
                return failedFrom(
                    discovery,
                    `The replacement candidate ${outcome.candidate ?? "record"} is still pending cleanup: ${String(outcome.error)}`,
                    retired,
                )
            }
        } catch (error) {
            return failedFrom(discovery, `The Fleet loop ${sessionID} could not be adopted: ${message(error)}`, retired)
        }
        return reconcileFrom(discovery, { adopted: true, ...withRetired })
    }

    const targetBlocked = (discovery: LoopDiscoveryResult, target: LoopReconcileInput["target"]): boolean => {
        if (target === undefined) return false
        if (target === null) return discovery.state !== "none" && discovery.state !== "pending"
        if (discovery.state === "unknown" || discovery.state === "ambiguous" || discovery.state === "none") return true
        if (discovery.state === "pending") return true
        return discovery.session !== target
    }

    const retiredOption = (retired: readonly LoopRetiredEntry[]) => (retired.length > 0 ? { retired } : {})

    const stoppedResult = (
        discovery: LoopDiscoveryResult,
        target: LoopReconcileInput["target"],
        retired: readonly LoopRetiredEntry[],
    ): LoopReconcileResult | undefined => {
        if (!targetBlocked(discovery, target)) return undefined
        return reconcileFrom(discovery, retiredOption(retired))
    }

    const releasePendingCreate = async (projectRoot: string, pending: string): Promise<LoopReconcileResult> => {
        const discovery = await observe(projectRoot)
        if (discovery.state === "none") return reconcileFrom(discovery)
        const refusal = pendingReleaseRefusal(discovery, pending)
        if (refusal !== undefined) return failedFrom(discovery, refusal)
        let reply: { action: string }
        try {
            reply = await deps.releaseCreate(projectRoot, { id: pending, generation: discovery.snapshot.generation })
        } catch (error) {
            return failedFrom(discovery, `The pending Fleet loop create ${pending} was not released: ${message(error)}`)
        }
        if (reply.action !== "released") {
            return failedFrom(
                discovery,
                `The pending Fleet loop create ${pending} was not released (${reply.action}); retry the restart.`,
            )
        }
        const next = await observe(projectRoot)
        if (next.state === "none") return reconcileFrom(next)
        const live = next.sessions.join(", ")
        return failedFrom(
            next,
            `The pending Fleet loop create ${pending} was released, but the Fleet loop state is now ${next.state}` +
                `${live ? ` (${live})` : ""}; resolve it before retrying.`,
        )
    }

    const reconcile = async (
        projectRoot: string,
        input: LoopReconcileInput = {},
        carried: readonly LoopRetiredEntry[] = [],
    ): Promise<LoopReconcileResult> => {
        if (input.releasePending !== undefined) return await releasePendingCreate(projectRoot, input.releasePending)
        let discovery = await observe(projectRoot)
        if (discovery.state === "unknown" || discovery.state === "ambiguous") {
            return reconcileFrom(discovery, retiredOption(carried))
        }
        const earlyStop = stoppedResult(discovery, input.target, carried)
        if (earlyStop) return earlyStop
        const retired: LoopRetiredEntry[] = [...carried]
        const fencedStep = await retireFenced(projectRoot, discovery, retired)
        if (fencedStep.kind === "return") return fencedStep.result
        discovery = fencedStep.discovery
        const fencedStop = stoppedResult(discovery, input.target, retired)
        if (fencedStop) return fencedStop
        if (discovery.state === "parentless") {
            const parentlessStep = await retireParentless(projectRoot, discovery, input, retired)
            if (parentlessStep.kind === "return") return parentlessStep.result
            discovery = parentlessStep.discovery
            const parentlessStop = stoppedResult(discovery, input.target, retired)
            if (parentlessStop) return parentlessStop
        }
        if (discovery.state !== "found") return reconcileFrom(discovery, retiredOption(retired))
        return await adoptFound(projectRoot, discovery, retired)
    }

    const checkReplacement = async (
        projectRoot: string,
        input: LoopReplacementCheckInput = {},
    ): Promise<LoopReplacementCheckResult> => {
        const discovery = await discoverLoopSession(projectRoot, deps)
        const sessions = discovery.loopSessions
        const observed = replacementObservation(discovery)
        if (discovery.state === "unknown") {
            return {
                ...observed,
                ok: false,
                error: `The Fleet loop cannot verify the existing Fleet loops before replacing one: ${String(discovery.error)}`,
            }
        }
        if (discovery.state === "ambiguous" || discovery.state === "parentless") {
            return { ...observed, ok: false, error: String(discovery.error) }
        }
        if (discovery.pendingCreate) {
            return {
                ...observed,
                ok: false,
                error:
                    `A previous Fleet loop create is still unresolved (${discovery.pendingCreate}); ` +
                    "no second Fleet loop was created.",
            }
        }
        const replaced = input.replaced
        if (input.retired === true) {
            if (discovery.state !== "none") {
                const live = String(discovery.session)
                return {
                    ...observed,
                    ok: false,
                    error:
                        `another Fleet loop is already live for this project (${live}); ` +
                        "archive it before replacing the Fleet loop",
                }
            }
            return { ...observed, ok: true }
        }
        if (discovery.state === "none") {
            if (replaced !== undefined) {
                return {
                    ...observed,
                    ok: false,
                    error:
                        `the Fleet loop ${replaced} is no longer live; ` +
                        "no replacement was created because the replacement target vanished",
                }
            }
            return { ...observed, ok: true }
        }
        if (discovery.state === "found" && discovery.session) {
            if (replaced === undefined || discovery.session !== replaced) {
                return {
                    ...observed,
                    ok: false,
                    error:
                        `another Fleet loop is already live for this project (${discovery.session}); ` +
                        "archive it before replacing the Fleet loop",
                }
            }
            const remaining = sessions.filter((id) => id !== replaced && id !== discovery.session)
            if (remaining.length > 0) {
                return {
                    ...observed,
                    ok: false,
                    error:
                        `other Fleet loops are already live for this project (${remaining.join(", ")}); ` +
                        "archive them before replacing the Fleet loop",
                }
            }
        }
        return { ...observed, ok: true }
    }

    return {
        discover: async (projectRoot) => await discoverLoopSession(projectRoot, deps),
        reconcile,
        checkReplacement,
    }
}
