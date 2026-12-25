import { orchestratorId, orchestratorLabel, type LoopInfo } from "./gui-controller.ts"
import type { ColumnSort, SortState } from "./ui-model.ts"

/** The persisted sort state shape a storage adapter stores and returns. */
export type StoredSortState = {
    readonly sync: boolean
    readonly active?: ColumnSort | undefined
    readonly columns: Readonly<Record<string, ColumnSort>>
}

/** The narrow persisting store the board uses for its shared sort state. */
export type BoardSortStore = {
    readonly value: StoredSortState | undefined
    ready(): boolean
    set(next: StoredSortState): void
}

/** Converts shared sort state into the persisted shape. */
export function storedSortState(state: SortState): StoredSortState {
    const columns: Record<string, ColumnSort> = {}
    for (const [column, sort] of Object.entries(state.columns)) {
        if (sort) columns[column] = { ...sort }
    }
    return {
        sync: state.sync,
        active: state.active ? { ...state.active } : undefined,
        columns,
    }
}

/** Restores shared sort state from the persisted shape. */
export function restoredSortState(stored: StoredSortState): SortState {
    return {
        sync: stored.sync,
        active: stored.active ? { ...stored.active } : undefined,
        columns: { ...stored.columns },
    }
}

/** The board lanes rendered by the GUI, in display order. */
export const BOARD_COLUMNS = [
    { id: "backlog", title: "Backlog" },
    { id: "ready", title: "Ready" },
    { id: "doing", title: "Doing" },
    { id: "review", title: "Review" },
    { id: "blocked", title: "Blocked" },
    { id: "done", title: "Done" },
    { id: "cancelled", title: "Cancelled" },
] as const

/** The loading spinner frames shared by the header and the column skeletons. */
export const SPINNER_FRAMES = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"

/** The frame after `index`, wrapping at the end of the cycle. */
export function nextSpinnerIndex(index: number): number {
    return (index + 1) % SPINNER_FRAMES.length
}

/** The spinner frame to render for a zero-based tick index. */
export function spinnerFrame(index: number): string {
    return SPINNER_FRAMES[index % SPINNER_FRAMES.length]
}

export type BoardNavigationPorts = {
    /** The mounted board session id. */
    sessionId(): string
    /** The host server id the session belongs to. */
    serverId(): string
    /** The most recent loop snapshot, or null before the first load. */
    loop(): LoopInfo | null
    /** Focus a tab on the host server. */
    openTab(server: string, id: string): void
    /** Translate a board label key. */
    t(key: string): string
}

export type BoardNavigationController = {
    /** Open the loop session tab when a loop exists. */
    openLoop(): void
    /** The loop parent to surface as an orchestrator, if it differs from this session. */
    orchestrator(): string | undefined
    /** Open the orchestrator session tab when one exists. */
    openOrchestrator(): void
    /** The label for the orchestrator button in its current state. */
    orchestratorButtonLabel(): string
}

/** Move the board's loop/orchestrator tab actions out of the JSX shell. */
export function createBoardNavigation(ports: BoardNavigationPorts): BoardNavigationController {
    const orchestrator = () => orchestratorId(ports.loop(), ports.sessionId())

    return {
        openLoop() {
            const sessionId = ports.loop()?.session
            if (!sessionId) return
            ports.openTab(ports.serverId(), sessionId)
        },
        orchestrator,
        openOrchestrator() {
            const parent = orchestrator()
            if (!parent) return
            ports.openTab(ports.serverId(), parent)
        },
        orchestratorButtonLabel() {
            return orchestratorLabel(
                ports.loop(),
                ports.sessionId(),
                ports.t("board.openOrchestrator"),
                ports.t("board.returnOrchestrator"),
            )
        },
    }
}

export type BoardSessionResetPorts = {
    clearStatus(): void
    clearTasks(): void
    clearLoop(): void
    clearError(): void
    clearFleetMissing(): void
    clearLoaded(): void
    closeDetail(): void
    closeRules(): void
    refresh(root: string): void
}

/** Reset every per-session board read model before loading the new session. */
export function resetBoardSession(ports: BoardSessionResetPorts, root: string): void {
    ports.clearStatus()
    ports.clearTasks()
    ports.clearLoop()
    ports.clearError()
    ports.clearFleetMissing()
    ports.clearLoaded()
    ports.closeDetail()
    ports.closeRules()
    ports.refresh(root)
}
