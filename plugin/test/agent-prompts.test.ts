import assert from "node:assert/strict"
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import test from "node:test"
import { fileURLToPath } from "node:url"

// Boundary kind (R-0003): state-based unit tests over the shipped orchestrator
// prompts, which are plain text assets with no collaborators.

const promptFiles = ["fleet-loop.md", "fleet.md"] as const

function readPrompt(name: string): string {
    return readFileSync(fileURLToPath(new URL(`../../agents/${name}`, import.meta.url)), "utf8")
}

function stuckWorkSection(prompt: string): string {
    const start = prompt.indexOf("### Stuck-work check")
    if (start === -1) return ""
    const end = prompt.indexOf("\n## ", start)
    return prompt.slice(start, end === -1 ? undefined : end).replace(/\s+/g, " ")
}

function blockedTriageSection(prompt: string): string {
    const start = prompt.indexOf("### Blocked-task triage")
    if (start === -1) return ""
    const end = prompt.indexOf("\n## ", start)
    return prompt.slice(start, end === -1 ? undefined : end).replace(/\s+/g, " ")
}

const blockedTriagePhrases: ReadonlyArray<readonly [string, string]> = [
    ["the user-decision tag", "`needs-user-decision`"],
    ["one precise question", "one precise question"],
    ["irreversible or destructive criterion", "irreversible or destructive action"],
    ["product-intent criterion", "conflict with the user's product intent"],
    ["spend criterion", "spend"],
    ["legal or security criterion", "legal or security question"],
    ["block reason as a claim", "A block reason is a claim, not a fact."],
    ["per-tick re-verification", "Re-verify it every tick against"],
    ["board state evidence", "board state (`fleet_show` status, dependencies, and deps_done)"],
    ["git evidence", "git HEAD and origin"],
    ["installed version evidence", "the installed plugin version"],
    ["dependency status evidence", "and dependency status"],
    ["no block from stale checkpoint text", "Never block a freshly unblocked task from old checkpoint text"],
    ["evidence gathered this tick", "Every block must cite evidence gathered this tick"],
    ["report names the evidence", "the tick report names that evidence"],
    ["unblock tool", "`fleet_unblock`"],
    ["retry tool", "`fleet_retry`"],
    ["refine tool", "`fleet_refine`"],
    ["add tool", "`fleet_add`"],
    ["dependency tool", "`fleet_dep`"],
    ["cancel tool", "`fleet_cancel`"],
    ["architect rerun on scope change", "Re-run the architect when the scope changed"],
    ["retry limit leads to split or re-scope", "retry limit triggers a split or re-scope, never idling"],
    ["quota wait instead of block", "never blocks: use `fleet_quota_wait`"],
    [
        "report must name an action or the true-user-decision reason",
        "The tick report may not list a blocked task without naming the action taken this tick, or why it is a true user decision.",
    ],
    ["multiple commands allowed", "Run as many of these commands as the cause needs"],
    [
        "explicit unblock after linking or re-scoping",
        "finish with an explicit `fleet_unblock` (or `fleet_cancel` when superseded)",
    ],
    [
        "unblock immediately after recording a prerequisite dependency",
        "Then call `fleet_unblock` on the original task immediately: the recorded dependency already prevents it from being claimed until the prerequisite is done, so it never stays blocked for that reason.",
    ],
    ["quota wait keeps the task in its lane", "keep the task in its lane"],
    ["quota wait eligibility only in ready or review", "Only tasks in ready or review can wait for quota"],
    ["quota wait rejects blocked tasks", "`fleet_quota_wait` rejects a blocked task"],
    ["early pass before dispatch", "The early pass is the one above, before dispatch."],
    [
        "post-dispatch triage of newly blocked tasks before the report",
        "after dispatch and before writing the tick report, run the late pass over every task that became blocked during this tick",
    ],
    ["does not weaken capacity and quota rules", "never weakens, the fill-capacity and quota-wait rules"],
]

const requiredPhrases: ReadonlyArray<readonly [string, string]> = [
    ["the stall threshold key", "ci_stall_minutes"],
    ["the default threshold", "(default: 20)"],
    ["run cancellation", "gh run cancel"],
    ["failed-job rerun", "gh run rerun --failed"],
    ["the shared per-head rerun budget", "at most 2 reruns per change request head across all its runs"],
    ["the budget sum over the head's runs", "sum over the head's runs of (attempt number - 1)"],
    ["rerun only while the sum is below 2", "request another rerun only while that sum is below 2"],
    ["the forge attempt number", "attempt,createdAt,startedAt,updatedAt"],
    ["a completed-cancelled branch", "Completed-cancelled branch"],
    ["cancel-eligibility evidence", "only if it was active past `ci_stall_minutes` before it was cancelled"],
    ["no rerun of an intentional cancel", "Never rerun a run cancelled before the threshold"],
    ["fix-task key", "`PR <number> head <sha> run <run-id>`"],
    ["fix-task reuse", "only add when none exists"],
    ["idempotent cancel repeated each tick", "repeat it each tick until the run completes"],
    ["never rerunning an incomplete run", "Never rerun a run that has not completed"],
    ["the queued/created timestamp fallback", "otherwise from the run's queued/created timestamp"],
    ["no stall action without a timestamp", "If neither is available, take no stall action"],
    [
        "a rejected rerun creating the keyed fix task",
        "if `gh run rerun --failed` is definitively rejected (for example HTTP 403)",
    ],
    ["the keyed-task check before any rerun", "before issuing any `gh run rerun`, look up the keyed fix task"],
    [
        "archived tasks included in the rejection check",
        "whether open, closed, or archived; if one exists, skip the rerun for that key",
    ],
    ["no retry of a rejected rerun", "skip further reruns for that key"],
    ["the keyed-task check before any cancel", "before issuing any `gh run cancel`, look up the keyed fix task"],
    [
        "archived tasks included in the cancel check",
        "whether open, closed, or archived; if one exists, skip the cancel for that key",
    ],
    [
        "a rejected cancel creating the keyed fix task",
        "if `gh run cancel` is definitively rejected (for example HTTP 403)",
    ],
    ["no retry of a rejected cancel", "skip further cancels for that key"],
    ["the forge error on the fix task", "with the forge error"],
    [
        "completed-cancelled runs in the budget-spent branch",
        "Budget spent on a stalled, failed, or threshold-eligible completed-cancelled run",
    ],
    ["the all-status lookup on the exhausted-budget path", "Before adding, run the same all-status keyed"],
    ["a fix task after the cap", "create a fix task with the run link and status"],
    ["an explicit log-unavailable reason", "state an explicit log-unavailable reason"],
    ["no orchestrator log diagnosis", "does not authorize you to diagnose the logs"],
    ["dead-owner release via host evidence", "explicit terminal or not-found result from that session's OpenCode host"],
    ["fleet_status only identifying the session", "`fleet_status` only identifies the session"],
    ["unchanged ownership when liveness is unknown", "leave ownership unchanged"],
    ["reviewer redispatch for stale reviews", "redispatch the reviewer and leave the review state unchanged"],
    ["dead-owner handoff", "`fleet_handoff`"],
    ["dead-owner recover", "`fleet_recover_leases`"],
    ["never only waiting", 'never only answer "waiting"'],
]

for (const file of promptFiles) {
    for (const [label, phrase] of requiredPhrases) {
        test(`${file} stuck-work check states ${label}`, () => {
            // Arrange
            const prompt = readPrompt(file)

            // Act
            const section = stuckWorkSection(prompt)

            // Assert
            assert.notEqual(section, "", "prompt has a Stuck-work check section")
            assert.ok(section.includes(phrase), `missing: ${phrase}`)
        })
    }

    test(`${file} runs the stuck-work check after fleet_recover_leases`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const recover = prompt.match(
            /`fleet_recover_leases` — requeue expired leases, then run the\s+Stuck-work check below\./,
        )

        // Assert
        assert.ok(recover, "recover step points at the stuck-work check")
    })

    test(`${file} describes lease recovery in current terms`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const start = prompt.indexOf("`fleet_recover_leases` — requeue expired leases")
        const end = prompt.indexOf("The `fleet_tick` result", start)
        const paragraph = start === -1 || end === -1 ? "" : prompt.slice(start, end).trim()

        // Assert
        assert.equal(
            paragraph,
            "`fleet_recover_leases` — requeue expired leases, then run the Stuck-work check below. It also releases tasks whose owner session is gone or idle past the grace.",
        )
    })
}

function dispatchSection(prompt: string): string {
    const start = prompt.indexOf("## Dispatch workers")
    if (start === -1) return ""
    const end = prompt.indexOf("<!-- architect-dispatch:start -->", start)
    return prompt.slice(start, end === -1 ? undefined : end).replace(/\s+/g, " ")
}

const dispatchPhrases: ReadonlyArray<readonly [string, string]> = [
    ["a per-tick fill of all free capacity", "Every tick, fill all free capacity"],
    ["reading free slots from fleet_status", "Read the free slots from `fleet_status`"],
    ["one claim per free slot", "repeat the claim once per free slot"],
    ["stopping at a full budget or no task", "Stop when the budget is full or a claim returns no task"],
    [
        "no load deferral while slots are free",
        "Never defer a ready task to limit load while `fleet_status` reports free slots",
    ],
    ["the dependency skip reason", "dependency (a dependency is not done or cancelled)"],
    [
        "the overlap skip reason naming the active task",
        "overlap (its `touches` overlap an active task; name that task)",
    ],
    ["the quota or budget skip reason", "quota or budget"],
    ["the retry limit skip reason", "retry limit"],
    ["skip reasons in the tick report", "state the reason for every skipped task in the tick report"],
    ["idle only after a claim returned none", "only after a claim attempt returned no task"],
    [
        "touches filled by the architect at claim time",
        "the architect fills `touches` from its decision with `fleet_refine`",
    ],
    ["overlap recheck and release", "release the task with an overlap reason"],
]

for (const file of promptFiles) {
    for (const [label, phrase] of dispatchPhrases) {
        test(`${file} dispatch section states ${label}`, () => {
            // Arrange
            const prompt = readPrompt(file)

            // Act
            const section = dispatchSection(prompt)

            // Assert
            assert.notEqual(section, "", "prompt has a Dispatch workers section")
            assert.ok(section.includes(phrase), `missing: ${phrase}`)
        })
    }

    test(`${file} never tells the loop to limit concurrent load`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const found = prompt.includes("limit concurrent load")

        // Assert
        assert.equal(found, false)
    })
}

test("fleet and fleet-loop prompts carry identical dispatch sections", () => {
    // Arrange
    const [loopPrompt, foregroundPrompt] = promptFiles.map(readPrompt)

    // Act
    const loop = dispatchSection(loopPrompt)
    const foreground = dispatchSection(foregroundPrompt)

    // Assert
    assert.notEqual(loop, "", "fleet-loop prompt has a Dispatch workers section")
    assert.equal(foreground, loop)
})

const workerDispatchInstruction =
    "For each claimed task, launch `fleet-worker` with a self-contained brief (see template). The brief includes the recorded architect decision. The worker runs on the workspace-configured `agent_models` worker role (see `README.md`); do not pin a worker model through OpenCode agent overrides, because conflicting pins are reported and never override workspace routing."

function workerDispatchParagraph(prompt: string): string {
    const start = prompt.indexOf("For each claimed task, launch `fleet-worker`")
    const end = prompt.indexOf("Launch all claimed workers in the same turn.", start)
    return start === -1 || end === -1 ? "" : prompt.slice(start, end).replace(/\s+/g, " ").trim()
}

for (const file of promptFiles) {
    test(`${file} dispatches workers on the workspace agent_models worker role`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const paragraph = workerDispatchParagraph(prompt)

        // Assert
        assert.equal(paragraph, workerDispatchInstruction)
    })
}

const batchedSpawnPhrases = [
    ["batched architect spawns", "spawn all needed architects in the same turn"],
    ["design recording and overlap recheck", "record each design decision and recheck overlap"],
    ["batched worker spawns", "spawn all claimed workers in the same turn"],
] as const

for (const file of promptFiles) {
    test(`${file} batches architect and worker spawns instead of serializing claims`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const serialized = prompt.includes("before the next claim")
        const missing = batchedSpawnPhrases.filter(([, phrase]) => !prompt.includes(phrase)).map(([label]) => label)

        // Assert
        assert.equal(serialized, false, "a claim must not wait for a spawn before the next claim")
        assert.deepEqual(missing, [])
    })
}

test("fleet and fleet-loop prompts carry identical stuck-work sections", () => {
    // Arrange
    const [loopPrompt, foregroundPrompt] = promptFiles.map(readPrompt)

    // Act
    const loop = stuckWorkSection(loopPrompt)
    const foreground = stuckWorkSection(foregroundPrompt)

    // Assert
    assert.notEqual(loop, "", "fleet-loop prompt has a Stuck-work check section")
    assert.notEqual(foreground, "", "fleet prompt has a Stuck-work check section")
    assert.equal(foreground, loop)
})

test("fleet and fleet-loop prompts carry identical blocked-task triage sections", () => {
    // Arrange
    const [loopPrompt, foregroundPrompt] = promptFiles.map(readPrompt)

    // Act
    const loop = blockedTriageSection(loopPrompt)
    const foreground = blockedTriageSection(foregroundPrompt)

    // Assert
    assert.notEqual(loop, "", "fleet-loop prompt has a Blocked-task triage section")
    assert.equal(foreground, loop)
})

function everyTickSteps(prompt: string): string[] {
    const start = prompt.indexOf("## Every tick")
    const end = prompt.indexOf("\n### ", start)
    return prompt
        .slice(start, end)
        .split(/\n(?=\d+\. )/)
        .slice(1)
        .map((step) => step.replace(/\s+/g, " "))
}

for (const file of promptFiles) {
    test(`${file} tick checklist orders early triage, dispatch, late triage, then the report`, () => {
        // Arrange
        const steps = everyTickSteps(readPrompt(file))

        // Act
        const at = (needle: string) => steps.findIndex((step) => step.includes(needle))
        const early = at("Blocked-task triage, early pass")
        const dispatch = at("fill the available capacity with workers")
        const late = at("Blocked-task triage, late pass")
        const report = at("Write the tick report last")

        // Assert
        assert.equal(early >= 0 && early < dispatch && dispatch < late && late < report, true)
    })

    test(`${file} late triage rechecks capacity and re-dispatches until no eligible work or free slot remains`, () => {
        // Arrange
        const section = blockedTriageSection(readPrompt(file))

        // Act
        const phrases = [
            "repeat until no eligible work or no free slot remains",
            "recheck `fleet_status` capacity and claim and dispatch the newly eligible work in the same tick",
            "Triage any new blocks from those claims before reporting",
            "Bound retries of an unchanged task, not the number of rounds",
        ].filter((phrase) => !section.includes(phrase))

        // Assert
        assert.deepEqual(phrases, [])
    })
}

for (const file of promptFiles) {
    for (const [label, phrase] of blockedTriagePhrases) {
        test(`${file} blocked-task triage states ${label}`, () => {
            // Arrange
            const section = blockedTriageSection(readPrompt(file))

            // Act
            const found = section.includes(phrase)

            // Assert
            assert.equal(found, true, `missing: ${phrase}`)
        })
    }
}

const quotaTriageInstruction =
    "Quota or model unavailability never blocks: use `fleet_quota_wait` and keep the task in its lane. Only tasks in ready or review can wait for quota. `fleet_quota_wait` rejects a blocked task."

function quotaTriageItem(prompt: string): string {
    const section = blockedTriageSection(prompt)
    const start = section.indexOf("Quota or model unavailability never blocks:")
    if (start === -1) return ""
    const end = section.indexOf("5. The tick report", start)
    return section.slice(start, end === -1 ? undefined : end).trim()
}

for (const file of promptFiles) {
    test(`${file} blocked-task triage quota item states the complete in-lane quota wait rule`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const item = quotaTriageItem(prompt)

        // Assert
        assert.equal(item, quotaTriageInstruction)
    })
}

for (const file of promptFiles) {
    test(`${file} passes the task and role to the architect quota call`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const found = prompt.includes('fleet_quota({ "for_review": 3, "task": "<id>", "role": "architect" })')

        // Assert
        assert.equal(found, true)
    })

    test(`${file} passes the task and diff size to the reviewer quota call`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const found = prompt.includes('"task": "<id>", "diff_lines": <changed lines in the diff>')

        // Assert
        assert.equal(found, true)
    })
}

for (const file of promptFiles) {
    for (const role of ["architect", "reviewer", "verifier"]) {
        test(`${file} launches the ${role} on its role selection`, () => {
            // Arrange
            const prompt = readPrompt(file).replace(/\s+/g, " ")
            const phrase = `\`role_selections\` model for ${role === "architect" ? "`architect`" : "its role"}`

            // Act
            const found = prompt.includes(phrase)

            // Assert
            assert.equal(found, true, `missing: ${phrase}`)
        })
    }

    test(`${file} uses the fallback only when it is the role selection`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")
        const phrase =
            "the fallback is launched only when it is that selection, which means the smart models are proven unavailable"

        // Act
        const found = prompt.includes(phrase)

        // Assert
        assert.equal(found, true, `missing: ${phrase}`)
    })

    test(`${file} launches on the role selection, not the first selected model`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const found = prompt.includes("first selected model")

        // Assert
        assert.equal(found, false)
    })
}

for (const file of promptFiles) {
    test(`${file} routes architect model exhaustion through quota wait, not block`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")
        const phrase =
            "When the failure is no available model (quota or model exhaustion), never call `fleet_block`: release the task to ready and use `fleet_quota_wait`"

        // Act
        const found = prompt.includes(phrase)

        // Assert
        assert.equal(found, true, `missing: ${phrase}`)
    })
}

const touchesInstruction = "list exact repository-relative file paths, not bare directories"

for (const file of ["fleet-architect.md", ...promptFiles]) {
    test(`${file} requires file-level touches`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const found = prompt.includes(touchesInstruction)

        // Assert
        assert.equal(found, true, `missing: ${touchesInstruction}`)
    })
}

// Contract kind: the red/green phase wording is shared by the C# prompt tests.
const redGreenRoles = [
    "fleet.md",
    "fleet-loop.md",
    "fleet-architect.md",
    "fleet-reviewer.md",
    "fleet-verifier.md",
] as const

const redGreenPhrases: ReadonlyArray<string> = [
    "red evidence",
    "user-observed",
    "documentation-only, mechanical, or no testable behavior",
]

for (const file of redGreenRoles) {
    test(`${file} requires red evidence of user-observed behavior`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const missing = redGreenPhrases.filter((phrase) => !prompt.includes(phrase))

        // Assert
        assert.deepEqual(missing, [])
    })
}

for (const file of ["fleet.md", "fleet-loop.md", "fleet-reviewer.md"] as const) {
    test(`${file} blocks missing red evidence as S1`, () => {
        // Arrange
        const prompt = readPrompt(file).replace(/\s+/g, " ")

        // Act
        const found = /[Mm]issing red evidence is S1/.test(prompt)

        // Assert
        assert.equal(found, true)
    })
}

test("fleet and fleet-loop share an identical red/green block", () => {
    // Arrange
    const block = (prompt: string): string => {
        const start = prompt.indexOf("<!-- red-green:start -->")
        const end = prompt.indexOf("<!-- red-green:end -->")
        return start === -1 || end <= start ? "" : prompt.slice(start, end).replace(/\s+/g, " ")
    }

    // Act
    const loopBlock = block(readPrompt("fleet-loop.md"))
    const foregroundBlock = block(readPrompt("fleet.md"))

    // Assert
    assert.notEqual(loopBlock, "")
    assert.equal(loopBlock, foregroundBlock)
})

test("the testing guide documents the red/green phase without private identifiers", () => {
    // Arrange
    const guide = readFileSync(fileURLToPath(new URL("../../docs/TESTING.md", import.meta.url)), "utf8").replace(
        /\s+/g,
        " ",
    )

    // Act
    const hasSection = guide.includes("## Red/green phase") && guide.includes("blocks the change request as S1")
    const leaks = /T-\d{4}|fleet\/|\/Users\/|\.fleet|coordinator/.test(guide)

    // Assert
    assert.equal(hasSection, true)
    assert.equal(leaks, false)
})

const agentsDirectory = new URL("../../agents/", import.meta.url)

function glossaryAliases(glossary: string): string[] {
    const lines = glossary.replace(/\r\n/g, "\n").split("\n")
    const start = lines.indexOf("| Canonical term | Meaning | Aliases to avoid |")
    if (start === -1) return []
    const aliases: string[] = []
    for (let i = start + 2; i < lines.length && lines[i].startsWith("|"); i++) {
        const cells = lines[i].split("|")
        if (cells.length < 5) continue
        aliases.push(
            ...cells[3]
                .split(",")
                .map((alias) => alias.trim())
                .filter((alias) => alias !== ""),
        )
    }
    return aliases
}

function findAliasViolations(markdown: string, aliases: readonly string[]): Array<[number, string]> {
    const hits: Array<[number, string]> = []
    let inFence = false
    markdown
        .replace(/\r\n/g, "\n")
        .split("\n")
        .forEach((line, index) => {
            if (line.trimStart().startsWith("```")) {
                inFence = !inFence
                return
            }
            if (inFence) return
            const prose = line.replace(/`[^`]*`/g, " ")
            for (const alias of aliases) {
                const flags = alias === "PR" || alias === "MR" ? "" : "i"
                const escaped = alias.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
                if (new RegExp(`(?<![\\w-])${escaped}(?![\\w-])`, flags).test(prose)) hits.push([index + 1, alias])
            }
        })
    return hits
}

test("no agent prompt uses a glossary alias in prose", () => {
    // Arrange
    const glossary = readFileSync(fileURLToPath(new URL("../../docs/GLOSSARY.md", import.meta.url)), "utf8")
    const aliases = glossaryAliases(glossary)

    // Act
    const violations = readdirSync(agentsDirectory)
        .filter((name) => name.endsWith(".md"))
        .sort()
        .flatMap((name) =>
            findAliasViolations(readPrompt(name), aliases).map(([line, alias]) => `${name}:${line}:${alias}`),
        )

    // Assert
    assert.ok(aliases.includes("coordinator"))
    assert.deepEqual(violations, [])
})

test("the alias check flags prose but not code spans, fences, or longer words", () => {
    // Arrange
    const text = "ok\nAsk the Coordinator.\nUse `coordinator` and a PR.\n```\nPR\n```\nThe coordinators subagent."

    // Act
    const hits = findAliasViolations(text, ["coordinator", "PR"])

    // Assert
    assert.deepEqual(hits, [
        [2, "coordinator"],
        [3, "PR"],
    ])
})

for (const file of promptFiles) {
    test(`${file} names the current public board tools`, () => {
        // Arrange
        const prompt = readPrompt(file)

        // Act
        const missing = ["fleet_bind_session", "fleet_delivery_refresh", "fleet_recover_leases"].filter(
            (token) => !prompt.includes(token),
        )

        // Assert
        assert.deepEqual(missing, [])
    })
}

test("prompts keep machine-facing tool names and status tokens", () => {
    // Arrange
    const text = promptFiles.map(readPrompt).join("\n")

    // Act
    const missing = ["fleet_merge_pr", "not_initialized"].filter((token) => !text.includes(token))

    // Assert
    assert.deepEqual(missing, [])
})

const allAgentPromptFiles = [
    "fleet-architect.md",
    "fleet-loop.md",
    "fleet-reviewer.md",
    "fleet-scout.md",
    "fleet-verifier.md",
    "fleet-worker.md",
    "fleet.md",
] as const

const uiDesignGroupAnchors = [
    "1. Quantized design tokens",
    "2. Layout and spacing",
    "3. Visual hierarchy",
    "4. Typography",
    "5. Color",
    "6. Interaction and state machines",
    "7. Deterministic workflow",
] as const

const uiDesignGroupNames = [
    "Quantized design tokens",
    "Layout and spacing",
    "Visual hierarchy",
    "Typography",
    "Color",
    "Interaction and state machines",
    "Deterministic workflow",
] as const

const uiDesignPrincipleAnchors = [
    "constraint satisfaction and information architecture",
    "discrete design systems",
    "deterministic perceptual rules",
    "4, 8, 12, 16, 24, 32, 48, 64 px",
    "5–7 font sizes",
    "2–3 weights",
    "semantic color tokens (surface, muted text, accent) not raw hex",
    "2–3 radius and shadow/elevation levels",
    "lock invariants before building screens",
    "8px spatial grid",
    "4px only for tight micro-adjustments",
    "Gestalt proximity",
    "internal spacing between related items smaller than external spacing between unrelated groups",
    "favor whitespace over borders/dividers",
    "left-align text and labels",
    "avoid centering multi-line text",
    "400 regular vs 600–700 bold",
    "de-emphasize secondary elements rather than making primary louder",
    "high-contrast value with smaller muted label",
    "one clean sans-serif UI family and one monospace for code/logs/tabular numbers",
    "1.25 from 16px base",
    "12 caption, 14 secondary, 16 body, 20 section header, 25 page title, 31 hero",
    "45–75ch",
    "avoid >80",
    "line-height 1.4–1.6 body and 1.1–1.25 large headings",
    "HSL/OKLCH semantic roles",
    "60% neutral backgrounds/surfaces",
    "30% secondary cards/borders/body text",
    "10% accent reserved for primary actions/active tabs/links",
    "success green, warning amber/yellow, error red, info blue",
    "4.5:1",
    "3:1",
    "24px regular/18px bold",
    "interactive UI components/icons/input borders",
    "Fitts",
    "desktop primary targets at least 32–40px tall",
    "touch targets at least 44×44px",
    "actions near affected data",
    "Hick",
    "top-level navigation 5–7 items",
    "progressive disclosure",
    "default, hover, focus/visible keyboard outline, active/pressed, disabled, loading (skeleton/spinner), empty, and error (inline explanation + recovery action)",
    "priority 1/2/3",
    "grayscale layout using white/black/2–3 grays",
    "verify hierarchy before color",
    "verify WCAG contrast, keyboard focus states, empty/loading/error states",
] as const

const uiDesignPromptThresholds = [
    "4, 8, 12, 16, 24, 32, 48, 64 px",
    "8px",
    "4px",
    "5–7",
    "2–3",
    "400 regular vs 600–700 bold",
    "12, 14, 16, 20, 25, 31",
    "45–75ch",
    "1.4–1.6",
    "1.1–1.25",
    "HSL/OKLCH",
    "60/30/10",
    "4.5:1",
    "3:1",
    "32–40px",
    "44×44px",
    "5–7 top-level navigation items",
] as const

const retiredDesignPreviewNames = [
    "fleet-board-app-components.png",
    "fleet-board-app-default.png",
    "fleet-board-app-error.png",
    "fleet-board-app-filtered-detail.png",
    "fleet-board-components.png",
    "fleet-board-narrow-popup.png",
    "fleet-board-popup.png",
    "fleet-board-side-panel.png",
    "fleet-tui-components.png",
    "fleet-tui-narrow.png",
    "fleet-tui-panel.png",
    "fleet-tui-popup.png",
    "workflow-sample.png",
] as const

const retiredDesignFigNames = [
    "fleet-board-app.fig",
    "fleet-board.fig",
    "fleet-tui.fig",
    "workflow-sample.fig",
] as const

const retiredDesignStems = [
    "fleet-board-app-components",
    "fleet-board-app-default",
    "fleet-board-app-error",
    "fleet-board-app-filtered-detail",
    "fleet-board-components",
    "fleet-board-narrow-popup",
    "fleet-board-popup",
    "fleet-board-side-panel",
    "fleet-tui-components",
    "fleet-tui-narrow",
    "fleet-tui-panel",
    "fleet-tui-popup",
    "workflow-sample",
] as const

function escapeRegExp(value: string): string {
    return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
}

const retiredDesignReferencePattern = new RegExp(
    ["OpenPencil", "\\.fig\\b", ...retiredDesignPreviewNames, ...retiredDesignFigNames]
        .sort((left, right) => right.length - left.length)
        .map(escapeRegExp)
        .join("|"),
    "i",
)

function isRetiredDesignArtifact(fileName: string): boolean {
    const normalized = fileName.toLowerCase()
    return retiredDesignPreviewNames.some((name) => name.toLowerCase() === normalized) || normalized.endsWith(".fig")
}

function retiredDesignArtifactsIn(directory: string): string[] {
    return readdirSync(directory, { recursive: true, withFileTypes: true })
        .filter((entry) => !entry.isDirectory())
        .map((entry) => entry.name)
        .filter(isRetiredDesignArtifact)
}

function normalizedText(text: string): string {
    return text.replace(/\s+/g, " ").trim()
}

function fleetSkillsBlock(prompt: string): string {
    const start = prompt.indexOf("<!-- fleet-skills:start -->")
    const end = prompt.indexOf("<!-- fleet-skills:end -->")
    return start === -1 || end <= start ? "" : normalizedText(prompt.slice(start, end))
}

const runArtifactsStart = "<!-- run-artifacts:start -->"
const runArtifactsEnd = "<!-- run-artifacts:end -->"
const existingMarkedBlocks: ReadonlyArray<readonly [string, string]> = [
    ["<!-- fleet-skills:start -->", "<!-- fleet-skills:end -->"],
    ["<!-- root-agent-boundary:start -->", "<!-- root-agent-boundary:end -->"],
    ["<!-- architect-dispatch:start -->", "<!-- architect-dispatch:end -->"],
    ["<!-- red-green:start -->", "<!-- red-green:end -->"],
]

function runArtifactsBlock(prompt: string): string {
    const start = prompt.indexOf(runArtifactsStart)
    const end = prompt.indexOf(runArtifactsEnd)
    return start === -1 || end <= start ? "" : normalizedText(prompt.slice(start + runArtifactsStart.length, end))
}

function markerInsideExistingBlock(prompt: string, marker: string): boolean {
    const position = prompt.indexOf(marker)
    return (
        position !== -1 &&
        existingMarkedBlocks.some(([startMarker, endMarker]) => {
            const start = prompt.indexOf(startMarker)
            const end = prompt.indexOf(endMarker)
            return start !== -1 && end > start && position > start && position < end
        })
    )
}

function readSkillBody(id: string): string {
    const raw = readFileSync(fileURLToPath(new URL(`../../skills/${id}/SKILL.md`, import.meta.url)), "utf8")
    return normalizedText(raw.slice(raw.indexOf("\n---", 3) + 4))
}

test("all seven agent prompts share an identical run-artifacts block outside marked blocks", () => {
    // Arrange
    const prompts = allAgentPromptFiles.map((name) => readPrompt(name))
    const requiredPhrases = [
        "## Run artifacts",
        "Never commit testing, verification, review, or reference design artifacts",
        "interim screenshots",
        "before/after captures",
        "VM captures",
        "logs and evidence files",
        "reference design inputs",
        "reviewed HTML/CSS mockups or reference screenshots",
        "Archive reviewed mockups and reference screenshots as board/task attachments or ignored artifact output, never committed to the product repository",
        "visual changes update the reviewed mockup or reference screenshot before corresponding product code",
        "Intentional maintained test fixtures read by maintained tests or builds remain allowed",
        "board/task attachments",
        "submission evidence",
        "ignored CI/VM artifact output",
    ]

    // Act
    const blocks = prompts.map(runArtifactsBlock)
    const misplaced = allAgentPromptFiles.filter(
        (_, index) =>
            markerInsideExistingBlock(prompts[index], runArtifactsStart) ||
            markerInsideExistingBlock(prompts[index], runArtifactsEnd),
    )
    const missingPhrases = requiredPhrases.filter((phrase) => !blocks[0].includes(phrase))

    // Assert
    assert.equal(
        blocks.every((block) => block !== ""),
        true,
        "every prompt has a run-artifacts block",
    )
    assert.equal(new Set(blocks).size, 1, "all seven prompts share one run-artifacts block")
    assert.deepEqual(misplaced, [])
    assert.deepEqual(missingPhrases, [])
})

test("fleet-testing skill carries its run-artifact commit rule", () => {
    // Arrange
    const skill = readSkillBody("fleet-testing")
    const requiredPhrases = [
        "## Run artifacts",
        "Never commit interim testing, verification, or review artifacts",
        "logs and evidence files",
        "before/after visual captures",
        "VM captures",
        "reference design inputs",
        "reviewed mockups and reference screenshots",
        "Archive reviewed mockups and reference screenshots as task attachments or ignored artifact output, never committed to the product repository",
        "visual changes update the reviewed mockup or reference screenshot before corresponding product code",
        "Intentional maintained test fixtures read by maintained tests or builds remain allowed",
        "board task attachments",
        "submission evidence",
        "ignored CI/VM artifact output",
    ]

    // Act
    const missingPhrases = requiredPhrases.filter((phrase) => !skill.includes(phrase))

    // Assert
    assert.deepEqual(missingPhrases, [])
})

test("fleet-ui-design skill carries its distinct run-artifact commit rule", () => {
    // Arrange
    const skill = readSkillBody("fleet-ui-design")
    const requiredPhrases = [
        "## Run artifacts",
        "Never commit reference mockups or reference screenshots",
        "interim screenshots",
        "before/after visual evidence",
        "VM captures",
        "logs and evidence files",
        "testing, verification, and review artifacts",
        "Archive reviewed HTML/CSS mockups or reference screenshots as task attachments or ignored artifact output, never committed to the product repository",
        "visual changes update the reviewed mockup or reference screenshot before corresponding product code",
        "Intentional maintained test fixtures read by maintained tests or builds remain allowed",
        "task attachments",
        "ignored CI/VM artifact output",
    ]

    // Act
    const missingPhrases = requiredPhrases.filter((phrase) => !skill.includes(phrase))

    // Assert
    assert.deepEqual(missingPhrases, [])
})

test("the design workflow archives reviewed design inputs without committing them", () => {
    // Arrange
    const workflow = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/design-workflow.md", import.meta.url)), "utf8"),
    )
    const requiredPhrases = [
        "reviewed HTML/CSS mockups or reference screenshots",
        "archived as board/task attachments or ignored artifact output, never committed to the product repository",
        "visual changes update the reviewed mockup or reference screenshot before corresponding product code",
        "Never commit interim screenshots, before/after captures, VM captures, logs, or other testing, verification, review, or reference design artifacts",
        "Intentional maintained test fixtures read by maintained tests or builds remain allowed",
        "board/task attachments, in submission evidence, or in ignored CI/VM artifact output",
        "guarded test VM runner",
    ]

    // Act
    const missingPhrases = requiredPhrases.filter((phrase) => !workflow.includes(phrase))
    const staleWording =
        workflow.includes("mockups stay tracked") ||
        workflow.includes("reference screenshots stay tracked") ||
        workflow.includes("may be added under `docs/design/`")

    // Assert
    assert.deepEqual(missingPhrases, [])
    assert.equal(staleWording, false)
})

test("design docs direct future inputs and evidence to task attachments", () => {
    // Arrange
    const designReadme = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/design/README.md", import.meta.url)), "utf8"),
    )
    const visualGuide = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/testing-visual-regression.md", import.meta.url)), "utf8"),
    )
    const boardApp = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/BOARD_APP.md", import.meta.url)), "utf8"),
    )
    const requiredPhrases = [
        "Future reference screenshots, mockups, or design-input updates from any source are archived as board/task attachments or ignored artifact output, never committed to the product repository",
        "Future mockups and reference screenshots from any source are design inputs under the same boundary, archived as board/task attachments or ignored artifact output, never committed to the product repository",
        "Generated launch and measurement evidence is local run output and is never tracked",
        "New runs direct evidence to board/task attachments or ignored artifact output",
        "leave existing evidence files unchanged",
    ]

    // Act
    const documents = [designReadme, visualGuide, boardApp]
    const missingPhrases = requiredPhrases.filter((phrase) => !documents.some((doc) => doc.includes(phrase)))
    const staleWording = [
        ...documents.filter((doc) => doc.includes("tracked verbatim")),
        ...documents.filter((doc) => doc.includes("authoritative design inputs")),
        ...documents.filter((doc) => doc.includes("Committed evidence lives in")),
        ...documents.filter((doc) => doc.includes("historical committed evidence")),
    ]

    // Assert
    assert.deepEqual(missingPhrases, [])
    assert.deepEqual(staleWording, [])
})

test("fleet-worker prompt stages explicit paths and checks branch commits for artifacts", () => {
    // Arrange
    const prompt = normalizedText(readPrompt("fleet-worker.md"))

    // Act
    const missingPhrases = [
        "Stage explicit paths only (`git add <path>`)",
        "never with `git add -A` or `git add .`",
        "inspect the task branch range (`git log --name-status <base>..HEAD`) and confirm no run artifacts were committed, excluding intentional maintained test fixtures read by maintained tests or builds",
        "A committed testing, verification, review, or mockup artifact is S1",
        "Remove it by rewriting only your own unpushed task commits",
        "If the branch or any affected commit was already pushed, do not rewrite it: block the task with the commit and paths instead of submitting",
        "Do not rewrite published history: amend or rebase only your own unpushed task commits; never push or force-push",
    ].filter((phrase) => !prompt.includes(phrase))

    // Assert
    assert.deepEqual(missingPhrases, [])
})

test("fleet-reviewer prompt checks branch commits and blocks committed artifacts as S1", () => {
    // Arrange
    const raw = readPrompt("fleet-reviewer.md")
    const lines = raw.replace(/\r\n/g, "\n").split("\n")
    const start = lines.findIndex((line) => line.startsWith("Only these are **S1**"))
    const end = lines.findIndex((line) => line.startsWith("Everything else is a note."))
    const s1Text = normalizedText(lines.slice(start + 1, end).join(" "))

    // Act
    const prompt = normalizedText(raw)
    const requiredCommitCheck =
        "run-artifact hygiene: inspect the task branch range's changed paths (`git log --name-status <base>..HEAD`) for committed testing, verification, review, mockup, or reference design artifacts, excluding intentional maintained test fixtures read by maintained tests or builds; a committed run artifact is S1"
    const requiredS1Text =
        "a committed testing, verification, review, mockup, or reference design artifact, including interim screenshots, VM captures, logs, evidence, or reference design inputs, excluding intentional maintained test fixtures read by maintained tests or builds"

    // Assert
    assert.ok(prompt.includes(requiredCommitCheck))
    assert.ok(s1Text.includes(requiredS1Text))
})

test("fleet-verifier prompt fails on committed artifacts using git log --name-status", () => {
    // Arrange
    const prompt = normalizedText(readPrompt("fleet-verifier.md"))

    // Act
    const missingPhrases = [
        "FAIL if any commit in the task branch range (`git log --name-status <base>..HEAD`) contains a testing, verification, review, or reference design artifact",
        "including mockups, screenshots, VM captures, logs, or evidence, excluding intentional maintained test fixtures read by maintained tests or builds",
        "cite the commit and paths",
    ].filter((phrase) => !prompt.includes(phrase))

    // Assert
    assert.deepEqual(missingPhrases, [])
})

test("all seven agent prompts share the mandatory UI design direction block", () => {
    // Arrange
    const blocks = allAgentPromptFiles.map((name) => fleetSkillsBlock(readPrompt(name)))

    // Act
    const direction = blocks[0]

    // Assert
    assert.equal(
        blocks.every((block) => block !== ""),
        true,
        "every prompt has a fleet-skills block",
    )
    assert.equal(new Set(blocks).size, 1, "all seven prompts share one fleet-skills block")
    assert.ok(direction.includes("mandatory cross-project UI design direction"))
    assert.ok(direction.includes("`fleet-ui-design`"))
    assert.ok(direction.includes("tagged `visual` or touching UI surfaces, layout, interaction, or accessibility"))
    assert.ok(direction.includes("reviewed HTML/CSS mockup or reference screenshot"))
    assert.ok(direction.includes("recorded token, grid, type, color, target, and state constraints"))
    for (const group of uiDesignGroupNames) {
        assert.ok(direction.includes(group), `missing group: ${group}`)
    }
    for (const threshold of uiDesignPromptThresholds) {
        assert.ok(direction.includes(threshold), `missing threshold: ${threshold}`)
    }
})

const roleUiDuties: ReadonlyArray<readonly [string, readonly string[]]> = [
    [
        "fleet-architect.md",
        [
            "reviewed HTML/CSS mockup or reference screenshot",
            "recorded token, grid, type, color, target, and state constraints",
            "existing `WHY`, `BOUNDARIES/PORTS`, `TESTS`, and `RISKS` fields",
            "never add a decision field",
            "missing or unreviewed",
            "`DECISION: NEEDS_DECISION` or `SPLIT`",
            "instead of inventing values",
        ],
    ],
    [
        "fleet-worker.md",
        [
            "implement only from the reviewed HTML/CSS mockup or reference screenshot and the recorded token, grid, type, color, target, and state constraints",
            "observable checks",
            "screenshot or visible-state evidence",
            "do not invent visual values",
        ],
    ],
    [
        "fleet-reviewer.md",
        [
            "whether the diff implements the reviewed HTML/CSS mockup or reference screenshot and the recorded token, grid, type, color, target, and state constraints",
            "A UI design violation is S1 unless the review records an approved, documented exception",
            "a UI design violation of the reviewed HTML/CSS mockup or reference screenshot, the recorded token, grid, type, color, target, or state constraints, or of the mandatory UI design direction",
        ],
    ],
    [
        "fleet-verifier.md",
        [
            "run the declared UI checks and confirm screenshot/state evidence",
            "reviewed HTML/CSS mockup or reference screenshot",
            "recorded token, grid, type, color, target, and state constraints",
            "Missing or failing UI checks or evidence is FAIL",
        ],
    ],
    [
        "fleet-scout.md",
        [
            "report the affected UI surfaces",
            "reviewed HTML/CSS mockup or reference screenshot",
            "the available recorded token, grid, type, color, target, and state constraints",
            "missing constraint or implementation gap",
        ],
    ],
]

for (const [file, phrases] of roleUiDuties) {
    test(`${file} carries its role-specific UI design duty`, () => {
        // Arrange
        const prompt = normalizedText(readPrompt(file))

        // Act
        const missing = phrases.filter((phrase) => !prompt.includes(phrase))

        // Assert
        assert.deepEqual(missing, [])
    })
}

const uiDesignBriefField =
    'UI DESIGN: <the reviewed HTML/CSS mockup or reference screenshot, the recorded token, grid, type, color, target, and state constraints, and required UI checks, or "not applicable — <reason>">'

for (const file of promptFiles) {
    test(`${file} mirrors UI DESIGN fields and UI coverage in its briefs`, () => {
        // Arrange
        const prompt = normalizedText(readPrompt(file))

        // Act
        const fieldCount = prompt.split(uiDesignBriefField).length - 1

        // Assert
        assert.equal(fieldCount, 3, `${file} carries UI DESIGN in worker, reviewer, and verifier briefs`)
        assert.ok(prompt.includes("mandatory UI design direction"))
        assert.ok(prompt.includes("starts from the reviewed HTML/CSS mockup or reference screenshot"))
        assert.ok(
            prompt.includes("A UI design violation is S1 unless the review records an approved, documented exception"),
        )
        assert.ok(prompt.includes("For UI work, run the declared UI checks and confirm screenshot/state evidence"))
        assert.ok(prompt.includes("include observable checks and screenshot or visible-state evidence"))
    })
}

test("the UI design principles guide preserves all seven groups without private identifiers", () => {
    // Arrange
    const guide = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/UI-DESIGN-PRINCIPLES.md", import.meta.url)), "utf8"),
    )

    // Act
    const missing = [
        ...uiDesignGroupAnchors.filter((anchor) => !guide.includes(anchor)),
        ...uiDesignPrincipleAnchors.filter((anchor) => !guide.includes(anchor)),
        ...[
            "## Review checklist and question set",
            "reviewed HTML/CSS mockup or reference screenshot",
            "recorded token, grid, type, color, target, and state constraints",
            "recorded design constraints",
            "real-host visual evidence",
            "design inputs, not acceptance evidence",
        ].filter((anchor) => !guide.includes(anchor)),
    ]
    const leaks = /R-\d{4}|T-\d{4}|fleet\/|\/Users\/|\.fleet|owner_session|oc-fleet|OpenPencil/.test(guide)
    const productSpecific = /\b(board|sidebar|modal|popup)\b/i.test(guide)
    const staleArtifactRequirement = /artifact/i.test(guide)

    // Assert
    assert.deepEqual(missing, [])
    assert.equal(leaks, false)
    assert.equal(productSpecific, false)
    assert.equal(staleArtifactRequirement, false)
})

test("the UI design evidence maps seven groups to surviving verification", () => {
    // Arrange
    const evidenceUrl = new URL("../../docs/UI-DESIGN-EVIDENCE.md", import.meta.url)
    const raw = readFileSync(fileURLToPath(evidenceUrl), "utf8")
    const evidence = normalizedText(raw)
    const linkTargets = [...raw.matchAll(/\]\(([^)#]+)\)/g)]
        .map((match) => match[1])
        .filter((target) => !target.includes("://"))
    const survivingLinks = [
        "../plugin/test/board-model.test.ts",
        "../plugin/test/e2e/gui-presentation-regression.test.tsx",
        "../plugin/test/e2e/visual-regression.test.tsx",
        "../plugin/test/gui-regression.test.ts",
        "../plugin/test/tui-format.test.ts",
        "../apps/board-prototype/scripts/launch-check.sh",
    ]
    const requiredPhrases = [
        "The token, contrast, target, elevation, and eight-state constraints are verified by the board token, presentation, and collaboration tests; navigation count is a recorded contract constraint.",
        "the current app implementation does not implement all reviewed tokens, targets, and states; see [docs/BOARD_APP.md](BOARD_APP.md).",
        "the app does not implement all reviewed tokens ([docs/BOARD_APP.md](BOARD_APP.md)).",
        "app token and grid adoption is not verified.",
        "the 45–75 ch measure and app font adoption are review constraints without automated verification.",
    ]

    // Act
    const missingGroups = uiDesignGroupAnchors.filter((anchor) => !evidence.includes(anchor))
    const danglingLinks = linkTargets.filter(
        (target) => !existsSync(fileURLToPath(new URL(target, new URL("../../docs/", import.meta.url)))),
    )
    const missingPhrases = requiredPhrases.filter((phrase) => !evidence.includes(phrase))
    const hasFollowUp = /follow-up/i.test(evidence)

    // Assert
    assert.deepEqual(missingGroups, [])
    assert.deepEqual(danglingLinks, [])
    assert.deepEqual(missingPhrases, [])
    assert.equal(hasFollowUp, false)
    assert.ok(evidence.includes("| Principle group | Recorded constraint | Surviving verification | Status |"))
    assert.ok(evidence.includes("design inputs, not acceptance evidence"))
    assert.ok(evidence.includes("real-host visual evidence"))
    assert.equal(/specimen/i.test(evidence), false)
    for (const link of survivingLinks) {
        assert.ok(evidence.includes(link), `missing surviving verification link: ${link}`)
    }
})

test("the board app doc describes the current read-only client without pending-work wording", () => {
    // Arrange
    const doc = normalizedText(readFileSync(fileURLToPath(new URL("../../docs/BOARD_APP.md", import.meta.url)), "utf8"))
    const requiredPhrases = [
        "The current implementation in `apps/board-prototype/` is the active read-only client. It does not implement all reviewed tokens, targets, and states.",
        "Code signing is not configured, and accessibility is not verified.",
    ]

    // Act
    const missingPhrases = requiredPhrases.filter((phrase) => !doc.includes(phrase))
    const hasFollowUp = /follow-up/i.test(doc)

    // Assert
    assert.deepEqual(missingPhrases, [])
    assert.equal(hasFollowUp, false)
})

test("the fleet-ui-design skill is self-contained, project-neutral, and preserves all thresholds", () => {
    // Arrange
    const skill = readFileSync(fileURLToPath(new URL("../../skills/fleet-ui-design/SKILL.md", import.meta.url)), "utf8")
    const body = normalizedText(skill.slice(skill.indexOf("\n---", 3) + 4))

    // Act
    const missing = [
        ...uiDesignGroupAnchors.filter((anchor) => !body.includes(anchor)),
        ...uiDesignPrincipleAnchors.filter((anchor) => !body.includes(anchor)),
        "default, hover, focus, active, disabled, loading, empty, and error",
        "keyboard operation",
        "Accessibility and visual review",
    ].filter((anchor) => !body.includes(anchor))
    const productSpecific = /\b(board|sidebar|modal|popup)\b/i.test(body)
    const privateTerms = /selected VM|OpenPencil|oc-fleet|T-\d{4}|\/Users\//.test(body)

    // Assert
    assert.deepEqual(missing, [])
    assert.equal(productSpecific, false)
    assert.equal(privateTerms, false)
})

test("the design workflow links the portable UI principles and requires reviewed constraints before implementation", () => {
    // Arrange
    const workflow = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/design-workflow.md", import.meta.url)), "utf8"),
    )

    // Act
    const missing = [
        "[docs/UI-DESIGN-PRINCIPLES.md](UI-DESIGN-PRINCIPLES.md)",
        "recorded token, grid, type, color, target, and state constraints",
        "before implementation",
        "The recorded token, grid, type, color, target, and state constraints live in [docs/UI-DESIGN-EVIDENCE.md](UI-DESIGN-EVIDENCE.md) and in each UI task's `UI DESIGN:` brief. See [docs/design/README.md](design/README.md) for the design inputs.",
    ].filter((phrase) => !workflow.includes(phrase))

    // Assert
    assert.deepEqual(missing, [])
})

test("the design workflow, live docs, skill, and prompts use reviewed mockups or screenshots with real-host evidence", () => {
    // Arrange
    const liveDocs = [
        "docs/design-workflow.md",
        "docs/UI-DESIGN-PRINCIPLES.md",
        "docs/design/README.md",
        "docs/UI-DESIGN-EVIDENCE.md",
        "docs/testing-visual-regression.md",
        "docs/BOARD_APP.md",
    ]
    const requiredPhrases = [
        "reviewed HTML/CSS mockup or reference screenshot",
        "recorded design constraints",
        "real-host visual evidence",
        "design inputs, not acceptance evidence",
    ]
    const designInputPhrases = [
        "reviewed HTML/CSS mockup or reference screenshot",
        "recorded token, grid, type, color, target, and state constraints",
    ]
    const promptPhrases = [
        "reviewed HTML/CSS mockup or reference screenshot",
        "real-host visual evidence",
        "design inputs, not acceptance evidence",
    ]
    const workflow = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/design-workflow.md", import.meta.url)), "utf8"),
    )
    const guide = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/UI-DESIGN-PRINCIPLES.md", import.meta.url)), "utf8"),
    )
    const docs = liveDocs.map((relative) =>
        normalizedText(readFileSync(fileURLToPath(new URL(`../../${relative}`, import.meta.url)), "utf8")),
    )
    const prompts = allAgentPromptFiles.map((file) => normalizedText(readPrompt(file)))
    const skill = readFileSync(fileURLToPath(new URL("../../skills/fleet-ui-design/SKILL.md", import.meta.url)), "utf8")
    const skillBody = normalizedText(skill.slice(skill.indexOf("\n---", 3) + 4))
    const designDirectory = fileURLToPath(new URL("../../docs/design", import.meta.url))

    // Act
    const missingWorkflow = requiredPhrases.filter((phrase) => !workflow.includes(phrase))
    const missingGuideInputs = designInputPhrases.filter((phrase) => !guide.includes(phrase))
    const missingSkill = [
        ...promptPhrases.filter((phrase) => !skillBody.includes(phrase)),
        ...designInputPhrases.filter((phrase) => !skillBody.includes(phrase)),
        ...["recorded design constraints"].filter((phrase) => !skillBody.includes(phrase)),
    ]
    const promptsMissing = allAgentPromptFiles.filter((_, index) =>
        [...promptPhrases, ...designInputPhrases].some((phrase) => !prompts[index].includes(phrase)),
    )
    const docsRetired = liveDocs.filter((_, index) => retiredDesignReferencePattern.test(docs[index]))
    const docsWithSpecimens = liveDocs.filter((_, index) => /specimen/i.test(docs[index]))
    const promptsRetired = allAgentPromptFiles.filter((_, index) => retiredDesignReferencePattern.test(prompts[index]))
    const retiredArtifacts = retiredDesignArtifactsIn(designDirectory)

    // Assert
    assert.deepEqual(missingWorkflow, [])
    assert.deepEqual(missingGuideInputs, [])
    assert.deepEqual(missingSkill, [])
    assert.deepEqual(promptsMissing, [])
    assert.deepEqual(docsRetired, [])
    assert.deepEqual(docsWithSpecimens, [])
    assert.deepEqual(promptsRetired, [])
    assert.deepEqual(retiredArtifacts, [])
})

for (const name of [...retiredDesignPreviewNames, ...retiredDesignFigNames, "new-editor-export.fig"]) {
    test(`retired design artifact ${name} is rejected`, () => {
        // Arrange
        const candidate = name

        // Act
        const retired = isRetiredDesignArtifact(candidate)

        // Assert
        assert.equal(retired, true, `${name} must be rejected as a retired design artifact`)
    })
}

test("retired design artifacts are found at every depth under the design directory", () => {
    // Arrange
    const root = mkdtempSync(join(tmpdir(), "oc-fleet-design-scan-"))
    try {
        mkdirSync(join(root, "one", "two"), { recursive: true })
        mkdirSync(join(root, "one", ".hidden"), { recursive: true })
        mkdirSync(join(root, "one", "retired-directory.fig"), { recursive: true })
        writeFileSync(join(root, "one", "fleet-board-popup.png"), "")
        writeFileSync(join(root, "one", "nested-export.FIG"), "")
        writeFileSync(join(root, "one", "two", "Fleet-TUI-Panel.PNG"), "")
        writeFileSync(join(root, "one", "two", "fleet-board.fig"), "")
        writeFileSync(join(root, "one", ".hidden", "workflow-sample.png"), "")
        writeFileSync(join(root, "one", "reference-panel.png"), "")
        writeFileSync(join(root, "one", "two", "design-review.png"), "")
        writeFileSync(join(root, "one", "retired-directory.fig", "reference-inside.png"), "")

        // Act
        const retired = retiredDesignArtifactsIn(root).sort()

        // Assert
        assert.deepEqual(
            retired,
            [
                "Fleet-TUI-Panel.PNG",
                "fleet-board-popup.png",
                "fleet-board.fig",
                "nested-export.FIG",
                "workflow-sample.png",
            ].sort(),
        )
    } finally {
        rmSync(root, { recursive: true, force: true })
    }
})

test("the design README uses surviving labels without retired names or specimens", () => {
    // Arrange
    const readme = normalizedText(
        readFileSync(fileURLToPath(new URL("../../docs/design/README.md", import.meta.url)), "utf8"),
    )

    // Act
    const presentRetiredStems = retiredDesignStems.filter((stem) =>
        new RegExp(`(?<![a-z0-9-])${stem}(?![a-z0-9-])`, "i").test(readme),
    )
    const hasSpecimens = /specimen/i.test(readme)

    // Assert
    assert.deepEqual(presentRetiredStems, [])
    assert.equal(hasSpecimens, false)
})
