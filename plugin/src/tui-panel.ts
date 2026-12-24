import { parseTagInput, type LaneId, type TagFilters } from "./tui-format.ts"
import type { BoardTask } from "./tui-types.ts"
import type { ActionApi, TaskAction } from "./ui-actions.ts"

export type PanelActionPorts = {
    api(): ActionApi
    board(): { tasks: readonly BoardTask[]; query: string; tagFilters: TagFilters }
    tagLane(): LaneId | undefined
    boardTask(): BoardTask | undefined
    prompt(value: string): Promise<string | undefined>
    promptTags(title: string, value: string): Promise<string | undefined>
    openTask(task: Pick<BoardTask, "id">): Promise<void>
    refresh(): Promise<void>
    forgetDetail(): void
    applyFilter(value: string): void
    applyBoardTags(tags: readonly string[]): void
    applyLaneTags(lane: LaneId, tags: readonly string[]): void
    chooseAction(api: ActionApi, task: BoardTask): Promise<TaskAction | undefined>
    runAction(api: ActionApi, task: BoardTask, action: TaskAction, refresh: () => Promise<void>): Promise<void>
}

export type PanelActions = {
    actOn(task: BoardTask): Promise<void>
    filter(): Promise<void>
    boardTags(): Promise<void>
    laneTags(): Promise<void>
    openBoardTask(): Promise<void>
    actionsBoardTask(): Promise<void>
}

/**
 * Board-panel event flows: choosing and running a task action, applying the
 * filter prompt, and acting on the selected board card. Host effects arrive as
 * narrow ports so the shell only wires collaborators.
 */
export function createPanelActions(ports: PanelActionPorts): PanelActions {
    const actOn = async (task: BoardTask): Promise<void> => {
        const api = ports.api()
        const action = await ports.chooseAction(api, task)
        if (!action) return
        if (action === "show") {
            await ports.openTask(task)
            return
        }
        await ports.runAction(api, task, action, async () => {
            await ports.refresh()
            const exists = ports.board().tasks.find((item) => item.id === task.id)
            if (exists) await ports.openTask(exists)
            else ports.forgetDetail()
        })
    }

    const filter = async (): Promise<void> => {
        const value = await ports.prompt(ports.board().query)
        if (value === undefined) return
        ports.applyFilter(value)
    }

    const boardTags = async (): Promise<void> => {
        const value = await ports.promptTags("Filter board by tags", ports.board().tagFilters.board.join(" "))
        if (value === undefined) return
        ports.applyBoardTags(parseTagInput(value))
    }

    const laneTags = async (): Promise<void> => {
        const lane = ports.tagLane()
        if (!lane) return
        const current = ports.board().tagFilters.lanes[lane] ?? []
        const value = await ports.promptTags(`Filter ${lane} lane by tags`, current.join(" "))
        if (value === undefined) return
        ports.applyLaneTags(lane, parseTagInput(value))
    }

    const openBoardTask = async (): Promise<void> => {
        const task = ports.boardTask()
        if (task) await ports.openTask(task)
    }

    const actionsBoardTask = async (): Promise<void> => {
        const task = ports.boardTask()
        if (task) await actOn(task)
    }

    return { actOn, filter, boardTags, laneTags, openBoardTask, actionsBoardTask }
}

/** Move a detail scroller without going above the first line. */
export function scrollDetail(scroller: { scrollTop: number }, delta: number): void {
    scroller.scrollTop = Math.max(0, scroller.scrollTop + delta)
}
