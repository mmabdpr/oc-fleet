# oc-fleet

[![CI](https://github.com/mmabdpr/oc-fleet/actions/workflows/ci.yml/badge.svg?branch=dev)](https://github.com/mmabdpr/oc-fleet/actions/workflows/ci.yml)
[![CodeQL](https://github.com/mmabdpr/oc-fleet/actions/workflows/codeql.yml/badge.svg?branch=dev)](https://github.com/mmabdpr/oc-fleet/actions/workflows/codeql.yml)
[![License: AGPL-3.0-or-later](https://img.shields.io/badge/license-AGPL--3.0--or--later-blue.svg)](LICENSE)

A durable, parallel, self-driving agent fleet built around a shared kanban
board. It runs **inside OpenCode** as a TUI/GUI plugin; there is no separate
fleet CLI to operate.

The design goals are deliberate:

- **Parallel by default, sized by the work.** Independent tasks run in separate
  worktrees; the board's capacity budget is derived from task size and the
  machine, not from a hand-tuned worker count.
- **Thin slices, not waterfall.** No design phase. Refine one small task, ship
  it, review it, integrate it, repeat.
- **The board is the memory.** Conversations and sessions are disposable.
- **Autonomous by default.** Reversible decisions become recorded assumptions;
  questions are reserved for irreversible or external actions.
- **Review effort follows risk.** Trivial work can move; risky work gets more
  eyes and independent verification.
- **Never stops on quota or context.** Reviewers fall back to the configured
  fallback role, workers checkpoint and hand off, and the engine compacts the
  active session, rotating only if compaction fails.

The board lifecycle, loop policy, ticker lease, pause state, periodic reviews,
archive state, and tool dispatch are modern C# 15 on .NET 11, exposed over a
local stdio protocol. The TypeScript plugin is a thin OpenCode adapter: it
registers tools and commands,
forwards tool calls to the engine, renders the board, observes the loop session,
and carries out engine decisions. Data access is EF Core LINQ with typed
entities and short serializable transactions; there is no hand-written SQL in
the application. Roslyn analyzers (including Roslynator) run on every build.

## Branches and releases

`main` is the stable/release branch and `dev` is the integration branch;
short-lived branches merge into `dev` through change requests. Commits and
change request titles use
[Conventional Commits](https://www.conventionalcommits.org/).
Write subjects that describe the product change; ordinary product words such as
board, fleet, worktree, and kanban are allowed when they describe the change;
never replace descriptive words with placeholders such as `[redacted]`. Keep
internal metadata such as task IDs, `fleet/` branch names, and `.fleet` paths
out of commits and change request text. Releases are cut from `v<version>` tags
that match `plugin/package.json`. See [`CONTRIBUTING.md`](CONTRIBUTING.md) for
the full conventions.

## Requirements

- .NET SDK 11.0.101 (C# 15; pinned in `global.json`; verify with `dotnet --list-sdks`)
- git
- Node.js 25+ and npm 11+ (plugin typecheck, tests, and GUI checks)
- OpenCode V2

The board is SQLite through EF Core; the SDK brings the database engine, so
there is no separate runtime or SQL package to install.

## Install

The repository checkout is for development only. The running plugin is a local
release installed outside the checkout.

```sh
./install.sh
```

`install.sh` publishes the C# engine, builds the OpenCode plugin and its GUI,
packages a versioned local release under `artifacts/releases/`, and installs
that release into the standard local OpenCode locations:

- plugin: `${XDG_CONFIG_HOME:-$HOME/.config}/opencode/plugins/oc-fleet` (or
  under `$OPENCODE_CONFIG_DIR` when set)
- engine: `$HOME/.local/share/oc-fleet/engine`
- agents: `$HOME/.local/share/oc-fleet/agents`, linked into the OpenCode config
  `agents/` directory
- skills: `$HOME/.local/share/oc-fleet/skills`, linked into the OpenCode config
  `skills/` directory as `skills/fleet-*/SKILL.md`
- release archive: `$HOME/.local/share/oc-fleet/releases/oc-fleet-<version>.tar.gz`

It never edits `opencode.jsonc`, changes your default agent, or touches any
existing board. Point the global `opencode.json(c)` at the installed copy with
a path relative to the config directory:

```jsonc
{
  "plugins": [
    { "package": "./plugins/oc-fleet" }
  ]
}
```

Do not point `plugins` at the repository checkout. After a release install,
reload OpenCode (`/reload`) so the updated plugin and prompts load; if the
service keeps the previous plugin modules, restart the OpenCode service. See
[`docs/INSTALL.md`](docs/INSTALL.md) for the full local release/install,
verification, and rollback steps.

`install.sh` also installs the agent prompts in `agents/*.md` and links them into
the OpenCode config `agents/` directory; re-run it after pulling prompt changes,
then reload OpenCode. The `fleet.md` and `fleet-loop.md` root agents are
orchestrator-only: they keep the board moving, dispatch work, review, and
integrate, and delegate every investigation, fix, test, and root-cause analysis
to workers and scouts. See
[Installed agents](docs/INSTALL.md#installed-agents-and-design-routing).

It also installs the fleet skills `fleet-testing`, `fleet-cqrs`, and
`fleet-ui-design` under `$HOME/.local/share/oc-fleet/skills` and links them
into global discovery as `skills/fleet-*/SKILL.md`, where `$config_dir` is the
OpenCode config directory (see
[Standard locations](docs/INSTALL.md#standard-locations)). All seven fleet
prompts add the `skill` permission for `fleet-*` resources: worker and reviewer
retain `skill *` access with `*browser*` and `computer-use*` denies, while
architect, verifier, and scout allow only `fleet-*` skills. OpenCode registers
skill sources from lowest to highest precedence: built-in skills,
`.claude/skills`, `.agents/skills`, global config skills (`$config_dir/skills`),
project `.opencode/skills`, and explicit `skills` entries in `opencode.json(c)`;
a later source wins. Run `./install.sh`, verify with `./install.sh --verify`,
then reload OpenCode (`/reload`) or restart the OpenCode service. Rollback
reinstalls a previous release or runs `./uninstall.sh`; uninstall removes
managed `fleet*.md` agent links and `skills/fleet-*/SKILL.md` skill links while
preserving user skills, custom links, and configuration. See
[`docs/SKILLS.md`](docs/SKILLS.md).

### Model configuration

Model selection is local. Public agents intentionally omit `model:` frontmatter
so the plugin routes them from local configuration, and the repository contains
no provider or model identifiers. Copy the public template into the ignored
local config and replace its placeholders:

```sh
mkdir -p .fleet
cp config/fleet.example.json .fleet/config.json
```

`review_models` supplies the `primary`, `secondary`, and `fallback` reviewer
roles. `quota_status_keys` maps those roles to the keys emitted by your local
custom quota probe; it applies only to custom probes, and the built-in probe
ignores it (see [Reviewer quota probe](docs/INSTALL.md#reviewer-quota-probe)). `agent_models` is the single source of truth for the `fleet`,
`fleet-loop`, `worker`, `verifier`, and `scout` agents: the plugin passes the
configured `fleet-loop` model into the loop session creation and
applies the other role models to the installed agent definitions. Public agent
prompts stay model-free. All five roles are required; a missing or invalid
`agent_models` entry fails the tick with a clear configuration error instead of
falling back to the host default. Configure each value as
`provider/model` with an optional `#variant` suffix. These values outrank any
OpenCode user-level or project agent model pin; a competing pin is reported by
`fleet_models` and `fleet_doctor` with its source file (see the install guide).

Never commit `.fleet/config.json`; the Fleet directory is ignored on purpose.

## Quick start

Open your project in OpenCode, then use the command palette or slash commands:

```text
/fleet                 open the board
/fleet add             add a thin task
/fleet run             run one fleet tick now
/fleet loop            open the Fleet orchestrator session
/fleet pause           stop automatic ticks for this project
/fleet resume          resume automatic ticks
/fleet task            inspect/claim/review/finish a task
/fleet rules           list durable project rules
/fleet remember        add a rule the fleet must remember
/fleet context         show board + repository evidence (foreign WIP, branch, commits)
/fleet close           close the board panel (or press Esc)
/fleet init            initialize the board in this git repo
```

You can also ask the `fleet` agent directly, for example:

```text
Use the fleet to add a health endpoint with acceptance criteria, then start it.
```

The board opens in a session's side panel by default. In a narrow layout or
when a session has no shell tab, the plugin opens the board in a centered
pop-up instead. OpenCode keys the side region by shell tab and drops side-region
writes for those sessions (upstream issue
[anomalyco/opencode#67681](https://github.com/anomalyco/opencode/issues/67681);
fix PR [#67716](https://github.com/anomalyco/opencode/pull/67716)). The pop-up
fallback works without changing the Interface layout or editing
`drafts.sqlite`, and does not depend on that fix landing.

Use **Fleet: Toggle board
view** or the board's **Side panel** / **Popup** button to switch between the
side panel and a centered pop-up; the choice is remembered. When a layout cannot
show a side region, the toggle keeps the pop-up instead of storing an unusable
side preference. The board is also available from the command palette
(**Fleet: Open board**). The GUI plugin
renders a full kanban
with columns for backlog, ready, doing, review, blocked, done, and cancelled.
Clicking a card opens a centered task-detail pop-up with its acceptance criteria,
formatted description, metadata, clickable parent/dependencies, children with
titles and statuses, reviews, verification, activity, and task actions. Parent,
child, and dependency links push onto a navigation trail with Back and
breadcrumbs, so related work can be explored without closing the pop-up. The
panel also links to the Fleet loop
session. The GUI plugin adds the same panel, commands, and task actions to
OpenCode Desktop. The engine wakes the `fleet` orchestrator only when the board has work: ready
tasks, actionable backlog tasks, reviews pending, finished tasks waiting for
integration, expired leases, or backlog tasks missing acceptance criteria. A
parked backlog item without acceptance criteria, or one deliberately held by a
user, does not trigger ticks. It does not burn tokens just because a task is in
progress or the board is intentionally idle.

`claim_next` tries the ready queue first. When no ready task is claimable and
capacity is free, it promotes the highest-priority actionable backlog task and
claims it in the same atomic operation. Actionable means the task has acceptance
criteria, is not user-held or blocked, is not too large to start, has every
dependency satisfied (done or cancelled), and its declared touches do not
overlap active work.
Promotion changes only the board status: title, body, acceptance, touches, size,
risk, and dependencies are never rewritten. Priority rescaling applies as
described below, and the promoted task keeps its clamped priority.
`fleet_status` exposes the
actionable-backlog count and a stalled flag with the reason no ready task is
claimable, so an idle fleet is explicit rather than silent.

Priority runs from 0 to 100, where a higher number is more urgent and 50 is the
default. Tasks at 80 or above are high priority. Rescaling runs inside the same
serializable write as the triggering change: adding a high-priority task,
updating or refining a task to a higher high priority, retrying a non-ready
high-priority task, or promoting a backlog task on claim. Existing active tasks
(anything not done or cancelled) are clamped to 0..100 and grouped by priority
with creation-time and identifier tie-breaks. Rescaling shifts only the block
that collides with the new clamped target, stopping at the first free priority;
above-target tasks are allocated top-down and are never raised. Distinct groups
keep a reserved slot while headroom exists, and ties separate deterministically
by creation time and identifier. When a bound is saturated, overflow keeps its
deterministic tie order at the lowest available slot instead of leaving the
0..100 scale. The changed task receives its clamped target, and repeating the
same priority is idempotent. Low-priority writes leave existing values in place
apart from clamping, and sync imports route through the add path at the default
priority 50, so imports do not trigger high-priority rescaling. Reads and claims
order tasks by priority descending, then creation time ascending, then
identifier ascending; reads never rescale or otherwise mutate the board.
Existing stored priorities are not normalized on open; rescaling applies on
these write paths.

Before every tick the engine also checks the loop session: a busy session is not
sent another tick, a session waiting on a user form is left alone, and a tick
already queued is not duplicated. If a completed tick made no board progress,
the engine backs off for 60 seconds. Loop decisions and state live in the C#
engine (`.fleet/loop/state.json`); the plugin only supplies raw session facts
and carries out the returned action.

Pause is engine state, never a conversation-only decision. Automatic ticks stop
only while the `.fleet/loop/paused` marker exists; the marker records the
reason, and `fleet_status`, the TUI, and the GUI show `paused` with that reason
and `needs_tick: false`. `fleet_pause` and `/fleet pause` write the marker and
stop new tick admission. A TUI/GUI pause also cancels queued `fleet tick` and
`fleet tick (forced)` prompts through the real OpenCode inbox, never a user
message; the server-side tool attempts a best-effort interrupt of the current
loop turn, and an automatic (non-forced) tick that was already queued resolves
once through `fleet_tick`, which reports the pause so the loop acknowledges it
without board work; a forced tick instead proceeds with board work.
`fleet_resume` and `/fleet resume` delete the marker. A loop agent must never
answer a tick with a conversational "stopped" message or refuse ticks one by
one. See [Loop pause and resume](docs/loop-pause-resume.md).

The orchestrator runs in a visible **Fleet loop** session. A tick started from
a user session creates the loop as its child; the board has a link to it, and
`/fleet loop` opens it. The loop keeps its own context, model, and compaction
policy, and the board remains the durable record if it is retired.

## The loop

1. **Refine** a small task: acceptance command, touches, size, risk. When the
   task changes production code or tests around an unowned boundary in an
   external system, add the `Boundary:` declaration described below. When the
   task changes a read path, a write path, or persistence in an external system,
   add the `CQRS:` declaration as well. When the task changes runtime,
   user-facing, or externally loaded behavior, add the `Active-entry:`
   declaration described below naming the shipped entrypoint and exact proof
   command.
2. **Claim** it. `fleet_claim_next` tries the ready queue, promotes an
   actionable backlog task when no ready task is claimable, atomically checks
   dependencies, the automatic capacity budget, retry limits, and file-touch
   overlap, then creates a worktree.
3. **Implement** the thin slice in that worktree. Commit early and often.
4. **Checkpoint** durable progress if context grows:
   `fleet_checkpoint` with the current state and next step.
5. **Submit** only with a clean worktree and a commit:
   `fleet_submit` with summary, tests, and evidence.
6. **Review** according to risk, optionally **verify** risky work.
7. **Deliver** to the remote: push the reviewed branch, open/reuse a change
   request, run an independent reviewer model over the delivered diff, wait for
   green CI and an approving review, then merge it. Only then is the task done.
   Repositories without an `origin` remote use local finish and integration
   instead.

Workers run in parallel when their declared `touches` do not overlap and the
automatic capacity budget allows it. If two tasks might edit the same files, the
board serializes them rather than risking a merge conflict; if the machine is
small or the repo is large, the budget naturally lowers concurrency.

## Board states

| State | Meaning |
| --- | --- |
| `backlog` | Rough task; auto-promoted once specified, when no ready task is claimable |
| `ready` | Refined and eligible; unmet dependencies (anything but done or cancelled) and capacity still gate claiming |
| `doing` | One worker owns a lease and a worktree |
| `review` | Submitted; waiting for approvals and/or verification |
| `done` | Accepted and delivered: remote change request merged for remote repos, or integrated locally for local-only repos |
| `blocked` | Needs attention: retry limit, conflict, missing dependency, or user decision |
| `cancelled` | Abandoned deliberately |

Blocked means the fleet needs a decision or a fix. Cancelled means the work is
deliberately not being done. Use `fleet_cancel({ "id": "...", "reason": "..." })`
for obsolete or superseded tasks; they are terminal and do not wake the fleet.
Do not park obsolete work in Blocked.

A cancelled dependency does not gate its dependents: readiness treats `done`
and `cancelled` dependencies as satisfied, while `backlog`, `ready`, `doing`,
`review`, and `blocked` dependencies still block claiming until they are done.
The dependent stays responsible for re-scoping around the prerequisite that was
never delivered; there is no dependency-removal command.

Terminal tasks can be hidden from the active board with
`fleet_archive({ "id": "...", "reason": "..." })`. Only integrated `done` tasks
and `cancelled` tasks can be archived; `fleet_restore` brings them back. The
task remains in SQLite for history, but disappears from board columns and
counts. Archiving is for board hygiene, not deletion.

Sizes are `XS`, `S`, `M`, `L`. An `L` task cannot be made ready; split it. This
is the main defense against reintroducing waterfall-sized work.

## Repository context and foreign WIP

The board knows only work the fleet has recorded. An empty board does **not**
mean the repository is clean or idle. `fleet_context` gives the orchestrator a
read-only snapshot of branch, HEAD, `git status`, the last commit author, diff
stat, recent commits, tracked files, and board state. It is available
as a tool and requires no shell chaining.

If the repository has uncommitted changes or recent commits that the board did
not create, those are foreign WIP. The fleet may inspect and summarize them, but
it must not reset, clean, stash, checkout, or overwrite them. Continuing that
work becomes a thin task based on the current HEAD, with an assumption recording
that the foreign changes are preserved; if that is impossible, the task is
blocked with `foreign WIP conflict`.

## Capacity: automatic, size-aware, language-agnostic

There is no worker-count knob to tune. The fleet assigns weights (`XS`/`S` = 1,
`M` = 2, `L` = 4) and derives a concurrency budget from the machine: CPU count,
available memory, free disk, and the repository's tracked file count. A large
checkout or a memory-constrained laptop automatically gets fewer parallel
tasks; a big workstation gets more. This works the same for C++, Rust, Go,
TypeScript, or a docs repository.

The board panel shows the decision under `capacity` and `wip`, including the
measured facts and the reason. Claiming respects it atomically. Reliable
fallbacks are built in:

- unknown facts are treated conservatively, never as unlimited capacity;
- an idle board may run one task even if that task is heavier than the budget,
  so a single `M` task cannot starve forever;
- critical free disk space pauses new claims instead of risking a broken
  checkout;
- a failed worktree creation reverts the claim, leaving the task ready;
- `wip.doing` remains an optional fixed cap for an emergency override; `0`
  (the default) means automatic.

The AI owns the task estimates, not the machine policy: choose `size`, `touches`,
`risk`, and `priority` from the actual work, and update them when the work
teaches you something. Do not ask the user to choose a worker count.

For very large repositories, source isolation is still one git worktree per
active task. Build/test cost is controlled by honest `size` estimates and the
automatic budget; shared compiler caches or remote build farms belong to the
repository's own tooling, not to a fleet-specific configuration file.

## Risk and review

| Risk | Approvals | Verification | Typical use |
| --- | --- | --- | --- |
| `trivial` | 0 | no | docs, formatting, comments |
| `standard` | 1 | no | ordinary code change |
| `risky` | 2 (distinct reviewer roles) | 1 independent verifier | auth, data, migrations, concurrency |

`APPROVE` and `APPROVE_WITH_NOTES` both count as approval. `BLOCK` returns the
task to `ready` with the finding in its checkpoint. If only one reviewer role
is available, `fleet_finish` with a `degraded_review` reason records the
compromise instead of silently lowering the bar. Verification must pass on the
current commit; approvals for an old commit do not count after rework.

## Command/query declarations

Work that touches an external system or its persistence separates reads from
writes. The task body carries a short, risk-based declaration:

```text
CQRS:
Read/write impact: <state read; state mutated; external calls that read vs write>
Command/query boundary: <commands and their write port; queries and their read port>
Read-model plan: <projection shape and source; freshness; separate read store? no, or its own task>
Guardrail: <test or check that proves queries cannot write and commands use the write port>
```

A docs-only or read-only task records `CQRS: not applicable — <reason>` instead;
the declaration is not ceremony for every card. Reviewers reject a query that
depends on a write path and a command that bypasses its write port. Verifiers
run the named guardrail and fail when it is missing or skipped. The fields work
the same in any language: a module boundary, interface, trait, or protocol
counts as a port. See [`docs/CQRS.md`](docs/CQRS.md) for the checklist, a sample
declaration, and a worked review.

## Boundary-testing declarations

Work that adds or changes production code or tests around an unowned boundary —
a database, network, filesystem, process, platform SDK, clock, queue, or
identity source — carries a short, risk-based declaration in the task body:

```text
Boundary:
Test kinds: <each new or changed test and its kind; why each integration test is a true boundary>
Ports/adapters: <each unowned boundary -> narrow owned port -> adapter; no unowned mocks>
Composition root: <entry point that wires adapters and injected collaborators>
Contract tests: <suite/case that backs each port fake; crash doubles and the failure class each mirrors>
AAA: <how the tests keep one Arrange, one Act, one Assert block>
Guardrail: <architecture test or task-specific check; "none — <reason>" when no automatable check applies>
```

A task that changes no production code, no test, and no unowned boundary records
`Boundary: not applicable — <reason>` instead. This is not ceremony for every
card. Reviewers reject an integrated test used for our own component's basic
correctness, a mock or direct import of a type we do not own, a collaboration
stub with no contract case, a test that is not Arrange-Act-Assert, a service
locator, singleton, static mutable state, or inheritance-based reuse, and
business logic in the composition root. Verifiers run
the declared boundary tests and the named guardrail; a missing, skipped, or
excluded boundary test is a failure. The fields are language-neutral: an
interface, trait, protocol, or module boundary counts as a port. See
[`docs/BOUNDARY-PLAYBOOK.md`](docs/BOUNDARY-PLAYBOOK.md) for the four test
kinds, ports and adapters, contract suites, a sample declaration, and worked
reviews.

## Active-entry declarations

Work that changes runtime, user-facing, or externally loaded behavior must tie
its tests and proof to the shipped entrypoint the host or user actually loads.
The task body carries a short declaration:

```text
Active-entry:
Entry: <repository-relative shipped entrypoint or artifact>
Proof: <exact command that exercises that shipped entrypoint>
```

A documentation-only, mechanical, or otherwise non-runtime change records
`Active-entry: not applicable — <reason>` instead. The gate rejects a `not
applicable` declaration for a runtime change. `Entry:` must resolve to a shipped
artifact shape configured by `active_entry.shipped_patterns` and `Proof:` must
reference it. Submit evidence must contain the exact proof command; the gate
runs that command in the task worktree before accepting the submission. Finish
and delivery revalidate the declaration, require recorded proof evidence, and
rerun the proof against the shipped artifact. Rejections carry stable codes
such as `active_entry_declaration_missing`, `active_entry_unexported`, and
`active_entry_proof_failed`, reach no inner board write or delivery call, and
cannot be bypassed with `force`. Configuration lives under `active_entry` in
`config/fleet.example.json` (`enabled`, `runtime_patterns`, `shipped_patterns`,
`proof_timeout_seconds`). See
[`docs/ACTIVE-ENTRY-PLAYBOOK.md`](docs/ACTIVE-ENTRY-PLAYBOOK.md) for worked
package-export plugin and built CLI/service examples, the lifecycle workflow,
failure codes, and limits.

## Autonomy policy

Act without asking when the change is local and reversible. Record the choice:

```text
fleet_assume({ "task_id": "T-0001", "text": "Use SQLite FTS5", "why": "no external service needed" })
```

Ask a human only for:

- production deployment, release, or destructive remote operations
- destructive history/database/file operations
- spending money or changing credentials
- legal, security, privacy, or compliance decisions
- a genuine conflict in product intent where both options are expensive

Everything else should become a task, an assumption, or a review finding. Do
not stop the fleet to ask for permission to do ordinary engineering.

## Project rules and prevention

A task is one unit of work. An assumption is a reversible decision for one
task. A **project rule** is a constraint that outlives both.

Rules live in `.fleet/rules.json`; `.fleet/RULES.md` is generated for reading.
They are per repository and apply to every future fleet task. Examples:

- "No unnecessary heap allocations in hot paths."
- "All new public APIs need XML documentation."
- "Never edit generated files under `src/Generated/`."
- "Bug #123 must never recur; CI runs the regression check."

Add one with:

```text
/fleet remember
```

or:

```text
fleet_rule_add({
  "title": "Avoid unnecessary allocations",
  "text": "Do not introduce avoidable heap allocations in hot paths; prefer Span<T> and pooled buffers.",
  "kind": "requirement",
  "severity": "must",
  "scope": ["src/**"],
  "enforcement": "review",
  "source": "user"
})
```

Rules have:

- **kind**: policy, requirement, convention, or prevention
- **severity**: must or should
- **scope**: path globs; empty means repository-wide
- **enforcement**: review, command, or manual
- **check**: optional command that proves the rule
- **source**: user, agent, or bug
- linked **source_task** and **prevention_task**

Every tick loads the rules that apply to the work. The orchestrator puts
applicable `must` rules into worker, reviewer, and verifier briefs. Reviewers
block a violated must rule; verifiers fail it with the rule ID as evidence.

When a bug is found and fixed, the fleet records a lasting prevention:

1. add a `prevention` rule with `source: "bug"` and the original task
2. add an automated check when practical
3. if automating the check is non-trivial, create a kanban task and link it
   with `prevention_task`

Rules are reviewed periodically; the default interval is 30 days. The engine
reports `project rules review due` through the board's tick reasons.
`fleet_rules_review` creates one maintenance task (or reuses the linked one),
which merges duplicates, archives stale rules, resolves contradictions, tightens
scopes, and updates checks and prevention tasks. `fleet_rules_review_complete`
records the review and schedules the next one. `fleet_rules_review_status`
shows whether a review is due, when the last one happened, and when the next is
due.

The board itself is reviewed periodically; the default interval is 7 days. The
engine reports `board review due`, and `fleet_hygiene_pass` creates or reuses
one maintenance task. That task recovers leases, integrates finished work,
collects worktrees, fixes stale columns and metadata, splits oversized tasks,
cancels obsolete work, and archives terminal tasks that no longer need space.
`fleet_archive` is reversible with `fleet_restore`; archived tasks stay in
SQLite for history but disappear from the active board and counts.
`fleet_hygiene_pass_complete` records the review and schedules the next one.

That linked task is the promise that prevention is not forgotten. The rule
itself remains active even while the automation task is still on the board.

Rules are never deleted casually. Archive them when they no longer apply; the
history remains in `rules.json`. Do not edit `rules.json` or `RULES.md` by hand;
use `/fleet remember`, the Rules panel, or the `fleet_rule_*` tools.

## Quota-aware reviewers

Use `fleet_quota` with `{ "for_review": 1 }` to probe the existing quota
checker and get a reviewer plan:

- healthy primary and secondary reviewer roles first, with distinct roles for
  risky work
- unknown/error treated as a last-resort smart option
- the fallback role as the always-available reserve
- if both smart roles are exhausted, the fallback role still reviews, and
  `degraded_review` records why the second role was unavailable

The probe, role-to-probe status keys, and review model IDs are configurable in
the ignored `.fleet/config.json` (`quota_probe`, `quota_status_keys`,
`review_models`). Copy `config/fleet.example.json` to start. Quota never blocks
the board; it only changes who reviews.

## Context and long-running work

The board, not the chat, is the source of truth:

- workers write a checkpoint with the exact next step before handing off
- `fleet_handoff` returns the task to `ready` and reuses its worktree
- the orchestrator keeps context below ~350K tokens, compresses at ~160-250K,
  avoids large new work as it approaches 340K, and treats 400K as a hard
  ceiling
- the engine decides to run OpenCode full compaction at ~350K and continues in
  the same session; the plugin executes it. The plugin checks context on every
  15-second ticker poll: through tick admission while running, and through a
  paused-maintenance path while the pause marker is set. The board is the
  durable handoff
- DCP compression is the early, cheap layer. Full compaction is the reliable
  second layer. Session rotation is an engine decision used only after a
  context-limit error, a failed compaction, or repeated tick failures
- OpenCode's own auto-compaction is overflow safety only: with the default 15%
  buffer it starts around 850K on a 1M-token model, far above the quality
  budget

These are absolute token budgets, not percentages. A 1M-token context window
is a capacity limit, not a good working range.

The threshold and trigger are shared engine/plugin behavior, not project
configuration: every workspace that loads the installed plugin and engine gets
the same ~350K compaction bound, including while automatic ticks are paused.
Compaction is maintenance, not a tick: it never creates a loop session, never
prompts the loop, and never performs board work. A paused loop stays paused
until an explicit resume.

Full compaction is deliberately invisible: it replaces old chat detail with a
summary and continues in the same session. If a failure forces rotation, a
fresh session resumes from the board panel, `fleet_status`, and task
checkpoints. Either way the work is untouched.

## Loop ownership and stale services

Only one automatic ticker may drive a project at a time:

- the engine writes and renews `.fleet/loop/ticker.json` with an owner ID, PID,
  and heartbeat
- the lease is renewed every poll and can be taken over after 45 seconds
- a hot-reloaded or duplicate plugin instance sees a live lease and stays quiet
- the `.fleet/loop/paused` marker is the single source of truth for pause:
  the engine returns `needs_tick: false` while it exists, `loop_ticker` denies
  new claims, and the plugin refuses tick admission before prompting
- the marker is JSON with a reason; `fleet_status` exposes it as
  `paused_reason`, and the TUI/GUI show `PAUSED` with that reason instead of
  reporting an idle loop that still has work
- `fleet_tick` resolves every tick against the marker before board work, so an
  automatic (non-forced) tick already queued when the pause lands is
  acknowledged once with the pause reason and performs no work, while a forced
  tick proceeds with board work; a TUI/GUI pause also cancels queued
  `fleet tick` and `fleet tick (forced)` prompts through the real inbox without
  touching user messages; resuming deletes the marker and lets the next
  eligible tick run exactly once
- session restart or rotation does not remove the marker, so an intentional
  stop survives a new loop session; only an explicit resume clears it

OpenCode upgrades can leave an old `opencode serve --service` process behind.
That is especially easy to miss when one process listens on IPv4 and the newer
one on IPv6 at the same port. `fleet_doctor()` reports an
`opencode_services` check; more than one service process is a failure. Stale
services should be stopped manually, and any test harness that starts one must
use a unique data directory and clean it up with a trap.

## Glossary

Each project can keep a ubiquitous language: canonical terms, definitions, and
the aliases to avoid. It lives in `.fleet/glossary.json`, is seeded empty by
`fleet_init`, and is injected into worker, architect, reviewer, and verifier
briefs. See [docs/GLOSSARY.md](docs/GLOSSARY.md).

## Post-mortems

A major bug is not closed by the code fix alone. The fleet keeps a durable
post-mortem so the cause and prevention survive the session.

Post-mortems live in:

```text
.fleet/postmortems.json       source of truth
.fleet/POSTMORTEMS.md         generated readable view
```

Each entry records a `PM-0001` ID, title, summary, impact, root cause,
detection, resolution, prevention, severity (`major` or `critical`), status,
the originating task, linked rule IDs, and linked gate-task IDs. Create one with
`fleet_postmortem_add`, or inspect them with `fleet_postmortems` and
`fleet_postmortem_show`.

Every post-mortem must end in one or more prevention actions:

- a durable project rule, usually `kind: "prevention"` and `source: "bug"`;
- an automated check or gate, recorded in the rule's `check` field; or
- a linked kanban task when building the checker is non-trivial.

The orchestrator loads open post-mortems on every tick and passes any relevant
ones to reviewers and verifiers. Close a post-mortem with
`fleet_postmortem_close` only when every prevention action is implemented or
linked to a board task. Archiving or closing must never silently drop the
prevention.

## Remote delivery and local integration

For repositories with an `origin` remote, a reviewed task is delivered before
it can be done:

- `fleet_deliver` pushes the reviewed branch and opens or reuses a change
  request.
- `fleet_delivery_refresh` refreshes CI checks, remote reviews, mergeability,
  and merge state. For a stacked child whose parent has merged it also
  retargets the request: it rebases only the child's own commits onto the
  configured base,
  force-pushes the child branch with a lease, and edits the request base. A
  merged or closed child request, or a worktree head that is neither the
  submitted nor the delivered head, is refused without a push.
- `fleet_merge_pr` requires green checks, an approving review with no changes
  requested, and a mergeable request; it merges, records the remote merge SHA,
  and marks the task done.

Workers still never push. The orchestrator performs delivery after local
reviews and verification. Delivery state lives in `.fleet/deliveries.json`.

Public request text is generated from structured task fields, never copied from
the task body or acceptance criteria. The sanitizer redacts the model values in
the local config (including unmapped review/agent entries), structural
provider/model references, absolute paths, session ids, and internal identifier
metadata such as task IDs, `fleet/` branch names, and `.fleet` paths; it fails
closed when an existing local config cannot be read or parsed, rather than
publishing an unknown model value. Ordinary product words such as board, fleet,
worktree, and kanban are preserved in descriptive text, and placeholders such as
`[redacted]` are never produced for them. Reused requests are rewritten from
the same structured text. The published contract is documented in
[`docs/DELIVERY.md`](docs/DELIVERY.md).

For a local-only repository with no `origin` remote, `fleet_integrate` with
`{ "auto": true }` merges finished task branches into the local
`fleet/integration` branch with `--no-ff`. It:

- marks each task integrated at the merge commit
- aborts a conflicting merge, blocks the task, and creates a resolver task
- recognizes when a resolver has carried the original branch into integration
- runs `integration_test` from config if set
- fast-forwards the configured base branch when green; unrelated dirty paths are
  preserved, and Git refuses safely if promotion would overwrite them
- never pushes to a remote or opens a change request

## Useful operations

Everything is available from the board panel and the command palette. Agents
use the typed `fleet_*` tools:

```text
fleet_status
fleet_list({ "status": "review" })
fleet_list({ "tag": "backend" })
fleet_show({ "id": "T-0001", "reviews": true })
fleet_claim_next({ "owner": "fleet-worker" })
fleet_checkpoint({ "id": "T-0001", "note": "...", "next": "..." })
fleet_handoff({ "id": "T-0001", "note": "...", "next": "..." })
fleet_submit({ "id": "T-0001", "summary": "...", "tests": ["dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release => passed"] })
fleet_review({ "id": "T-0001", "family": "primary", "verdict": "APPROVE" })
fleet_verify({ "id": "T-0001", "status": "PASS", "evidence": "..." })
fleet_finish({ "id": "T-0001" })
fleet_integrate({ "auto": true })
fleet_rules({ "touches": ["src/**"] })
fleet_rule_add({ "title": "...", "text": "...", "severity": "must" })
fleet_hygiene_pass({})
fleet_archive({ "id": "T-0001", "reason": "completed and integrated" })
fleet_gc({})
fleet_stats({})
fleet_doctor({})
fleet_export({ "archive": "backup.zip" })
fleet_import({ "archive": "backup.zip", "verify_only": true })
fleet_import({ "archive": "backup.zip", "replace": true })
```

Tasks can carry tags: pass `tags` to `fleet_add` or `fleet_refine`
(omitted leaves them unchanged, `[]` clears them). Tags are trimmed,
lowercased, and de-duplicated; each is at most 64 characters with no
whitespace or commas, and a task holds up to 32. `fleet_list` accepts one
`tag` and returns only tasks carrying exactly that tag, before `limit` and
`offset` apply. `fleet_list` and `fleet_show` return a `tags` array.

The engine-driven loop starts automatically while the plugin is loaded. It uses
the same board-driven check.

### Backup and restore

The plugin tools and the optional development CLI share one archive format,
validation pipeline, and restore path. From the CLI in a checkout (for example
`dotnet run --project src/OcFleet.Cli -c Release -- <command>`, or the built
`fleetctl` command), backup and restore are one command each:

```sh
fleetctl export backup.zip --root .
fleetctl import backup.zip --verify-only
fleetctl import backup.zip --root ./restored-project
fleetctl import backup.zip --root ./restored-project --replace
```

`export` accepts `--include-config`; `import` accepts `--replace` for a
non-empty target and `--verify-only` to inspect an archive without resolving or
modifying any target. The plugin exposes the same operations as
`fleet_export` (`archive`, `include_config`) and `fleet_import` (`archive`,
`replace`, `verify_only`); both route through the engine and produce the same
results and stable error codes.

An archive is a portable zip with a deterministic manifest:

- `manifest.json` — schema `1`, format `oc-fleet-backup`, `includes_config`,
  warnings, and sorted entries with relative path, byte size, and SHA-256.
- `board.sqlite3` — a consistent SQLite snapshot of the board database.
- Durable file state under `.fleet/`: `rules.json`, `RULES.md`,
  `rules-review.json`, `board-review.json`, `archives.json`,
  `deliveries.json`, `postmortems.json`, `POSTMORTEMS.md`, `glossary.json`, and
  `sync/config.json`, `sync/links.json`, `sync/events.jsonl`, and
  `sync/state.json`.
- `attachments/<task-id>/<attachment-id>` — attachment bytes referenced by the
  board snapshot, preserving relative `storage_path` values.
- `config.json` — only when explicitly requested with `include_config` /
  `--include-config`. It carries the warning `config.json may contain local
  model identifiers and machine paths`, and is never included by default.

Ephemeral and derived state is excluded and never needed to restore a board:
worktrees and integration checkouts, lock files, logs, caches, loop/pause
runtime state, restore journals and rollback trees, and temporary staging
files. Archive bytes are written to a temporary sibling first and moved into
place only when complete.

Archive verification is read-only: it parses the manifest, checks the schema
and allowlisted entry paths, verifies byte sizes and SHA-256 checksums within
the limits, and reports manifest, checksum, and attachment status (`valid` or
`none`) without extracting into or modifying the target. Limits are 4,096
entries, 64 MiB per entry, 256 MiB total uncompressed size, 1 MiB manifest, and
10 MiB per attachment. Incompatible or corrupt bundles fail before any write
with stable error codes such as `unsupported_backup_schema`,
`invalid_backup_manifest`, `backup_checksum_mismatch`, `backup_size_mismatch`,
`backup_limit_exceeded`, `invalid_backup_entry`, `backup_read_failed`, and
`target_not_empty`.

Import into an empty fleet root extracts and validates the staged SQLite board
before applying it. A non-empty root is refused unless `replace` / `--replace`
is passed; replace uses a per-root lock, journal, and rollback tree and recovers
an interrupted replace on the next attempt. Unrelated local config, sync, and
loop state are preserved unless the archive includes them. To restore:

1. Verify the archive first (`fleetctl import backup.zip --verify-only` or
   `fleet_import` with `verify_only: true`).
2. Stop automatic ticks or close the board session before replacing a live
   project, and take a fresh backup of the current state if it is still needed.
3. Import into an empty directory or run replace against the target root.
4. Reopen the project and confirm the board, rules, and attachments load; reload
   or restart OpenCode after a rollout as described in
   [`docs/INSTALL.md`](docs/INSTALL.md).

## Layout

```
agents/                 fleet, fleet-loop, fleet-architect, fleet-worker, fleet-reviewer, fleet-verifier, fleet-scout
skills/                 fleet-testing, fleet-cqrs, fleet-ui-design SKILL.md skills
plugin/                 OpenCode server/TUI/GUI plugin (TypeScript/TSX)
src/OcFleet.Core/       EF Core board, task lifecycle, integration, quota, renderer
src/OcFleet.Engine/     stdio engine process used by the plugin
src/OcFleet.Cli/        optional headless CLI (development/debug)
tests/OcFleet.Tests/    xUnit behavior, concurrency, and integration tests
.fleet/                 per-project board, rules, worktrees, logs (git-excluded)
```

The board directory is created inside each project. It is added to
`.git/info/exclude`, so product commits stay clean.

## Logging diagnostics

The plugin uses the structured `PluginLog` pipeline documented in
[docs/LOGGING.md](docs/LOGGING.md). Server, GUI, and TUI events flow through
catalog-validated records submitted via the `gui_log` and `tui_log` RPC
methods, while engine lifecycle events enter the same pipeline. Records are
batched and delivered to the engine's structured log store asynchronously, so
logging never blocks or changes UI and board control flow.

## Memory and allocation discipline

The engine is optimized for long-lived, low-drama operation rather than
short-lived CLI calls:

- **Status is a projection**, not a full task load. It reads only the columns
  the board needs and batches dependencies, reviews, and verifications instead
  of issuing per-task queries.
- **List hydration is batched.** Dependencies, dependents, review counts, and
  verification state are loaded in bulk and joined in memory.
- **Glob matching is span-based.** Touch-overlap checks match spans without
  allocating a regular expression or string per comparison.
- **Large process output is capped.** Commands stream through pooled buffers;
  runaway build or test output cannot consume unbounded memory.
- **Git path scanning is streaming.** `git ls-files -z` is counted from bytes,
  and only the requested sample paths are decoded. A million-file repository is
  not materialized as one giant string.
- **Engine responses stream to stdout.** JSON is written directly to the output
  stream instead of building a second full-size string.
- **EF Core reads are `AsNoTracking()`**, contexts are short-lived, and capacity
  detection is cached briefly so a 3-second board refresh does not spawn git on
  every poll.
- **EF Core uses a generated compiled model**, so the runtime does not build the
  model on first query. Regenerate it when entities change.
- **Board rendering uses a display projection**, not full task records. Titles,
  sizes, risks, review counts, dependencies, and lease state are selected
  without loading bodies, acceptance text, checkpoints, or verification rows.
- **One engine serves every project root.** The plugin keeps a single stdio
  engine process and sends the project root with each request; the process stops
  after an idle timeout and respawns lazily.

On a synthetic 2,000-task board, the changes reduced measured allocations by
roughly:

| Operation | Before | After |
| --- | ---: | ---: |
| `StatusSummary` | ~182 MB, 480 ms | ~2.1 MB, 8.5 ms |
| `ListTasks` | ~140 MB, 451 ms | ~12.6 MB, 79 ms |
| Text board render | ~323 MB, 437 ms | ~8.9 MB, 51 ms |

`Span<T>` and pooled buffers are used where they remove real copies; normal
string-based code remains where the clarity cost would outweigh the allocation
savings. The .NET runtime and EF Core still have a fixed baseline footprint —
this is a small sidecar process, not a zero-memory one.

## Tests and quality gates

[`CONTRIBUTING.md`](CONTRIBUTING.md) lists the exact .NET and plugin commands CI
runs (restore, format, build, tests with coverage, lint, typecheck) and
describes the CI workflows. Real UI, end-to-end, visual, and coverage suites
launch host UI processes, so they run only inside the disposable VM:

```sh
bash scripts/oc-fleet-vm.sh run --suite coverage
```

See [`docs/TESTING.md`](docs/TESTING.md) for the VM setup and evidence
locations. .NET and plugin coverage are enforced at 100% across every metric;
[`docs/COVERAGE.md`](docs/COVERAGE.md) has the exact commands, documented
generated-code exclusions, and the negative proof.

The suite covers atomic parallel claims, dependency/capacity/touch gating, leases,
head-aware reviews and verification, degraded review, integration conflicts,
quota fallback, rendering, and the board-driven loop.

The testing doctrine behind the suite — programmer versus customer tests, the
four boundary test kinds, the collaboration/contract correspondence rule, and
the dependency-inversion design rules — is documented in
[`docs/TESTING.md`](docs/TESTING.md).

See `CHARTER.md` for the short list of principles this design is meant to
enforce.

## Optional board sync

Fleet can optionally mirror its board with a GitHub Project or GitLab issue
board. Sync is **disabled by default** and must never be enabled silently.

Start with a dry run:

```text
fleet_sync_plan({ "provider": "github", "remote_board": { "owner": "acme", "number": 4 } })
```

The plan discovers the board, snapshots remote items, and reports imports,
links, conflicts, and warnings without writing anything. Show the plan to the
user and wait for explicit confirmation before:

```text
fleet_sync_enable({ "confirmed": true, ... })
```

Once enabled, `fleet_sync_now` does pull → compare → push. It never deletes or
closes remote items, never creates a board, never overwrites unmapped fields,
and imports new remote issues into **Backlog**, never Ready. A remote Done is a
conflict unless Fleet has merged delivery evidence. `fleet_sync_status` reports
links, last run, and conflicts; `fleet_sync_disable` stops syncing and leaves
the remote untouched. See [docs/BOARD_SYNC.md](docs/BOARD_SYNC.md) for the full
reconciliation model.

## Acknowledgements

The testing doctrine and the dependency-inversion practices used by this
project are adapted from the writing and teaching of
[J.B. Rainsberger](https://blog.thecodewhisperer.com/). In particular:

- [Beware the Integrated Tests Scam series](https://blog.thecodewhisperer.com/series#beware-the-integrated-tests-scam-was-integrated-tests-are-a-scam)
  — programmer versus customer tests, integrated versus integration tests, and
  the collaboration and contract test kinds.
- [Dependency Inversion Principle series](https://blog.thecodewhisperer.com/series#dependency-inversion-principle-dip)
  — composition roots, injection granularity, narrow ports, and the rejection
  of service locators, singletons, and inheritance-based reuse.

Any mistakes in adapting these ideas are ours, not his.

## License

Licensed under the [GNU Affero General Public License v3.0 or later](LICENSE)
(SPDX: `AGPL-3.0-or-later`).
