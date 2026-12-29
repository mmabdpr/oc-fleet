import assert from "node:assert/strict"
import test from "node:test"
import type { FleetActions } from "../src/tui-controller.ts"
import { HELP_TEXT } from "../src/tui-controller.ts"
import { boardCommands, detailCommands, globalCommands } from "../src/tui-keys.ts"
import type { BoardCommandPorts, DetailCommandPorts, TuiKeyCommand } from "../src/tui-keys.ts"

function fakeActions(calls: string[]): FleetActions {
    return {
        open: () => {},
        closeBoard: () => {},
        toggleView: () => calls.push("toggleView"),
        selectViewMode: () => {},
        openLoop: async () => {
            calls.push("openLoop")
        },
        init: async () => {
            calls.push("init")
        },
        run: async () => {
            calls.push("run")
        },
        pause: async () => {
            calls.push("pause")
        },
        resume: async () => {
            calls.push("resume")
        },
        restartLoop: async () => {
            calls.push("restartLoop")
        },
        rules: async () => {
            calls.push("rules")
        },
        maintenance: async () => {
            calls.push("maintenance")
        },
        sync: async () => {
            calls.push("sync")
        },
        remember: async () => {
            calls.push("remember")
        },
        add: async () => {
            calls.push("add")
        },
        task: async () => {
            calls.push("task")
        },
        help: async () => {
            calls.push("help")
        },
        showContext: async () => {},
        handleArgument: async (input) => {
            calls.push(`handleArgument:${input ?? ""}`)
        },
    }
}

function globalCommand(commands: readonly TuiKeyCommand[], id: string): TuiKeyCommand {
    const match = commands.find((item) => item.id === id)
    if (!match) throw new Error(`missing command: ${id}`)
    return match
}

function fakeDetailPorts(calls: string[]): DetailCommandPorts {
    return {
        back: () => calls.push("back"),
        actions: () => calls.push("actions"),
        scroll: (delta) => calls.push(`scroll:${delta}`),
        previousAttachment: () => calls.push("previousAttachment"),
        nextAttachment: () => calls.push("nextAttachment"),
        addAttachment: () => calls.push("addAttachment"),
        openAttachment: () => calls.push("openAttachment"),
        removeAttachment: () => calls.push("removeAttachment"),
    }
}

function fakeBoardPorts(calls: string[]): BoardCommandPorts {
    return {
        moveTask: (delta) => calls.push(`moveTask:${delta}`),
        moveLane: (delta) => calls.push(`moveLane:${delta}`),
        open: () => calls.push("open"),
        actions: () => calls.push("actions"),
        refresh: () => calls.push("refresh"),
        tick: () => calls.push("tick"),
        togglePause: () => calls.push("togglePause"),
        sort: () => calls.push("sort"),
        direction: () => calls.push("direction"),
        sync: () => calls.push("sync"),
        loop: () => calls.push("loop"),
        orchestrator: () => calls.push("orchestrator"),
        filter: () => calls.push("filter"),
        boardTags: () => calls.push("boardTags"),
        laneTags: () => calls.push("laneTags"),
        close: () => calls.push("close"),
        toggleView: () => calls.push("toggleView"),
        help: () => calls.push("help"),
    }
}

test("global commands keep the fleet palette ids, groups, and bindings", () => {
    const calls: string[] = []

    const commands = globalCommands(fakeActions(calls), () => true)

    assert.deepEqual(
        commands.map((command) => command.id),
        [
            "oc-fleet.open",
            "oc-fleet.view",
            "oc-fleet.add",
            "oc-fleet.run",
            "oc-fleet.loop",
            "oc-fleet.pause",
            "oc-fleet.resume",
            "oc-fleet.restartLoop",
            "oc-fleet.rules",
            "oc-fleet.maintenance",
            "oc-fleet.sync",
            "oc-fleet.remember",
            "oc-fleet.task",
            "oc-fleet.init",
            "oc-fleet.help",
        ],
    )
    assert.ok(commands.every((command) => command.palette && command.group === "Fleet"))
    assert.deepEqual(globalCommand(commands, "oc-fleet.open").slash, { name: "fleet", arguments: true })
    assert.equal(globalCommand(commands, "oc-fleet.help").bind, "f1")
})

test("the open command forwards raw slash arguments", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.open",
    )

    await command.run("ready")

    assert.deepEqual(calls, ["handleArgument:ready"])
})

test("the view command toggles the board view", () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.view",
    )

    command.run()

    assert.deepEqual(calls, ["toggleView"])
})

test("the add command opens the add flow", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.add",
    )

    await command.run()

    assert.deepEqual(calls, ["add"])
})

test("the run command starts a tick flow", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.run",
    )

    await command.run()

    assert.deepEqual(calls, ["run"])
})

test("the loop command opens the loop session", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.loop",
    )

    await command.run()

    assert.deepEqual(calls, ["openLoop"])
})

test("the pause command pauses auto ticks", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.pause",
    )

    await command.run()

    assert.deepEqual(calls, ["pause"])
})

test("the resume command resumes auto ticks", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.resume",
    )

    await command.run()

    assert.deepEqual(calls, ["resume"])
})

test("the restart loop command restarts the loop session without a hotkey", async () => {
    // Arrange
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.restartLoop",
    )

    // Act
    await command.run()

    // Assert
    assert.deepEqual(calls, ["restartLoop"])
    assert.equal(command.bind, undefined)
})

test("the restart loop command uses the Fleet loop title and description", () => {
    // Arrange
    const command = globalCommand(
        globalCommands(fakeActions([]), () => true),
        "oc-fleet.restartLoop",
    )

    // Act
    const description = command.description

    // Assert
    assert.equal(command.title, "Fleet: Restart Fleet loop")
    assert.equal(description, "Replace the Fleet loop")
})

test("the open loop palette command uses the Fleet loop title", () => {
    // Arrange
    const commands = globalCommands(fakeActions([]), () => true)

    // Act
    const actual = globalCommand(commands, "oc-fleet.loop").title

    // Assert
    assert.equal(actual, "Fleet: Open Fleet loop")
})

test("the board loop command uses the Fleet loop title", () => {
    // Arrange
    const commands = boardCommands(fakeBoardPorts([]))

    // Act
    const actual = commands.find((command) => command.id === "oc-fleet.board.loop")?.title

    // Assert
    assert.equal(actual, "Fleet: Open Fleet loop")
})

test("the rules command opens the rules menu", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.rules",
    )

    await command.run()

    assert.deepEqual(calls, ["rules"])
})

test("the maintenance command opens the maintenance menu", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.maintenance",
    )

    await command.run()

    assert.deepEqual(calls, ["maintenance"])
})

test("the sync command opens the board sync menu", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.sync",
    )

    await command.run()

    assert.deepEqual(calls, ["sync"])
})

test("the remember command records a project rule", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.remember",
    )

    await command.run()

    assert.deepEqual(calls, ["remember"])
})

test("the task command opens task actions", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.task",
    )

    await command.run()

    assert.deepEqual(calls, ["task"])
})

test("the init command initializes the project", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.init",
    )

    await command.run()

    assert.deepEqual(calls, ["init"])
})

test("the help command opens the TUI help dialog", async () => {
    const calls: string[] = []
    const command = globalCommand(
        globalCommands(fakeActions(calls), () => true),
        "oc-fleet.help",
    )

    await command.run()

    assert.deepEqual(calls, ["help"])
})

test("help availability follows the injected dialog state", () => {
    const calls: string[] = []
    const commands = globalCommands(fakeActions(calls), () => false)

    assert.equal(globalCommand(commands, "oc-fleet.help").enabled?.(), false)
})

test("detail commands keep their ids and movement bindings", () => {
    const calls: string[] = []

    const commands = detailCommands(fakeDetailPorts(calls))

    assert.deepEqual(
        commands.map((command) => command.id),
        [
            "oc-fleet.detail.back",
            "oc-fleet.detail.backspace",
            "oc-fleet.detail.back-b",
            "oc-fleet.detail.actions",
            "oc-fleet.detail.up",
            "oc-fleet.detail.down",
            "oc-fleet.detail.pageup",
            "oc-fleet.detail.pagedown",
            "oc-fleet.detail.attachment-prev",
            "oc-fleet.detail.attachment-next",
            "oc-fleet.detail.attachment-add",
            "oc-fleet.detail.attachment-open",
            "oc-fleet.detail.attachment-remove",
        ],
    )
    assert.deepEqual(
        commands.map((command) => command.bind),
        ["escape", "backspace", "b", "a", "up", "down", "pageup", "pagedown", "[", "]", "u", "o", "x"],
    )
})

test("escape returns from the detail", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "escape")!

    command.run()

    assert.deepEqual(calls, ["back"])
})

test("backspace returns from the detail", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "backspace")!

    command.run()

    assert.deepEqual(calls, ["back"])
})

test("b returns from the detail", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "b")!

    command.run()

    assert.deepEqual(calls, ["back"])
})

test("a opens detail task actions", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "a")!

    command.run()

    assert.deepEqual(calls, ["actions"])
})

test("up scrolls the detail one line", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "up")!

    command.run()

    assert.deepEqual(calls, ["scroll:-1"])
})

test("down scrolls the detail one line", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "down")!

    command.run()

    assert.deepEqual(calls, ["scroll:1"])
})

test("pageup scrolls the detail one page", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "pageup")!

    command.run()

    assert.deepEqual(calls, ["scroll:-8"])
})

test("pagedown scrolls the detail one page", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "pagedown")!

    command.run()

    assert.deepEqual(calls, ["scroll:8"])
})

test("left bracket selects the previous attachment", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "[")!

    command.run()

    assert.deepEqual(calls, ["previousAttachment"])
})

test("right bracket selects the next attachment", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "]")!

    command.run()

    assert.deepEqual(calls, ["nextAttachment"])
})

test("u adds an attachment", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "u")!

    command.run()

    assert.deepEqual(calls, ["addAttachment"])
})

test("o opens the selected attachment", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "o")!

    command.run()

    assert.deepEqual(calls, ["openAttachment"])
})

test("x removes the selected attachment", () => {
    const calls: string[] = []
    const command = detailCommands(fakeDetailPorts(calls)).find((item) => item.bind === "x")!

    command.run()

    assert.deepEqual(calls, ["removeAttachment"])
})

test("board commands keep their ids and key bindings", () => {
    const calls: string[] = []

    const commands = boardCommands(fakeBoardPorts(calls))

    assert.deepEqual(
        commands.map((command) => command.id),
        [
            "oc-fleet.board.up",
            "oc-fleet.board.down",
            "oc-fleet.board.left",
            "oc-fleet.board.right",
            "oc-fleet.board.open",
            "oc-fleet.board.actions",
            "oc-fleet.board.refresh",
            "oc-fleet.board.tick",
            "oc-fleet.board.pause",
            "oc-fleet.board.sort",
            "oc-fleet.board.direction",
            "oc-fleet.board.sync",
            "oc-fleet.board.loop",
            "oc-fleet.board.coordinator",
            "oc-fleet.board.orchestrator",
            "oc-fleet.board.filter",
            "oc-fleet.board.tags",
            "oc-fleet.board.lane-tags",
            "oc-fleet.board.close",
            "oc-fleet.board.view",
            "oc-fleet.board.help",
        ],
    )
    assert.deepEqual(
        commands.map((command) => command.bind),
        [
            "up",
            "down",
            "left",
            "right",
            "enter",
            "a",
            "r",
            "t",
            "p",
            "s",
            "d",
            "y",
            "l",
            undefined,
            "c",
            "/",
            "g",
            "f",
            "escape",
            "v",
            "?",
        ],
    )
})

test("up moves to the previous task", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "up")!

    command.run()

    assert.deepEqual(calls, ["moveTask:-1"])
})

test("down moves to the next task", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "down")!

    command.run()

    assert.deepEqual(calls, ["moveTask:1"])
})

test("left moves to the previous lane", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "left")!

    command.run()

    assert.deepEqual(calls, ["moveLane:-1"])
})

test("right moves to the next lane", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "right")!

    command.run()

    assert.deepEqual(calls, ["moveLane:1"])
})

test("enter opens the selected task", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "enter")!

    command.run()

    assert.deepEqual(calls, ["open"])
})

test("a opens task actions for the selection", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "a")!

    command.run()

    assert.deepEqual(calls, ["actions"])
})

test("r refreshes the board", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "r")!

    command.run()

    assert.deepEqual(calls, ["refresh"])
})

test("t runs a tick", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "t")!

    command.run()

    assert.deepEqual(calls, ["tick"])
})

test("p pauses or resumes auto ticks", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "p")!

    command.run()

    assert.deepEqual(calls, ["togglePause"])
})

test("s opens the column sort picker", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "s")!

    command.run()

    assert.deepEqual(calls, ["sort"])
})

test("d flips the column sort direction", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "d")!

    command.run()

    assert.deepEqual(calls, ["direction"])
})

test("y toggles link sorts", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "y")!

    command.run()

    assert.deepEqual(calls, ["sync"])
})

test("the board sync command keeps the shared y shortcut and link sorts wording", () => {
    // Arrange
    const calls: string[] = []
    const commands = boardCommands(fakeBoardPorts(calls))

    // Act
    const command = commands.find((item) => item.id === "oc-fleet.board.sync")!

    // Assert
    assert.equal(command.bind, "y")
    assert.equal(command.title, "Fleet: Toggle link sorts")
    assert.ok(
        HELP_TEXT.includes(
            "Board controls: t tick · p pause/resume · s sort · d direction · y link sorts · l loop · c orchestrator.",
        ),
    )
    assert.doesNotMatch(command.title, /sort sync/i)
})

test("l opens the loop session", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "l")!

    command.run()

    assert.deepEqual(calls, ["loop"])
})

test("c opens the orchestrator session through the new command id", () => {
    // Arrange
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "c")!

    // Act
    command.run()

    // Assert
    assert.equal(command.id, "oc-fleet.board.orchestrator")
    assert.equal(command.title, "Fleet: Open orchestrator")
    assert.deepEqual(calls, ["orchestrator"])
})

test("the legacy coordinator command stays registered, unbound, and opens the orchestrator", () => {
    // Arrange
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.id === "oc-fleet.board.coordinator")!

    // Act
    command.run()

    // Assert
    assert.equal(command.bind, undefined)
    assert.equal(command.title, "Fleet: Open orchestrator")
    assert.deepEqual(calls, ["orchestrator"])
})

test("slash opens the filter prompt", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "/")!

    command.run()

    assert.deepEqual(calls, ["filter"])
})

test("escape closes the board", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "escape")!

    command.run()

    assert.deepEqual(calls, ["close"])
})

test("v toggles the board view", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "v")!

    command.run()

    assert.deepEqual(calls, ["toggleView"])
})

test("question mark opens help", () => {
    const calls: string[] = []
    const command = boardCommands(fakeBoardPorts(calls)).find((item) => item.bind === "?")!

    command.run()

    assert.deepEqual(calls, ["help"])
})

test("the g key opens the board tag filter and the f key opens the lane tag filter", () => {
    const calls: string[] = []
    const commands = boardCommands(fakeBoardPorts(calls))

    commands.find((item) => item.bind === "g")!.run()
    commands.find((item) => item.bind === "f")!.run()

    assert.deepEqual(calls, ["boardTags", "laneTags"])
})
