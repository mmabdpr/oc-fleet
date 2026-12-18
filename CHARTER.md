# Fleet charter

This is the short version. If a process decision is not covered here, prefer
the option that keeps work moving and preserves the ability to undo it.

## 1. Ship thin vertical slices

No design phase. A task must fit a small working slice with a concrete
acceptance check. Start with one to three tasks, then refine the next slice just
in time. A task that cannot be described as a thin slice is not ready; split it.

## 2. The board is the plan

The kanban board is the durable source of truth: task state, dependencies,
ownership, leases, checkpoints, review findings, and integration status. Chat
history is an implementation detail. Anything a future session needs must be on
the board before the current session ends.

## 3. Parallelize independent work

Workers claim tasks, not conversations. The board allows parallel claims only
when dependencies are done or cancelled (satisfied), the automatic size-aware
capacity budget allows it, and declared file ownership does not overlap. Declare
`--touches` and `--size` honestly; the AI updates them as it learns. Serializing
two tasks is cheaper than resolving one avoidable conflict, and the fleet
derives concurrency from the machine rather than making the user tune a worker
count.

## 4. Review effort follows risk

Trivial changes can move without review. Standard changes get one independent
reviewer. Risky changes get two distinct reviewer roles and independent
verification. A reviewer only blocks on a concrete correctness, security, data,
or maintainability defect that matters at this slice; style and optional
improvements are notes, not blocks. `APPROVE_WITH_NOTES` is approval.

## 5. Autonomy with recorded assumptions

Do not ask for permission to do ordinary, local, reversible engineering. Record
the decision with `fleet_assume`. Ask a human only for remote publication,
destructive operations, spending, legal/security/privacy decisions, or a real
product-intent conflict where both paths are expensive.

## 6. Rules outlive tasks

Tasks finish; project rules stay. A constraint the user states, or one learned
from a real bug, goes into the durable rule book, not just into the task that
happened to expose it. Future workers, reviewers, and verifiers load the
applicable rules before acting. A violated `must` rule blocks review or fails
verification.

When a bug reveals a reusable prevention, record a prevention rule. If enforcing
it automatically is non-trivial, create a linked prevention task so the work is
tracked on the board; the rule remains even if that task is deferred. Strengthen
an existing rule or check instead of accumulating duplicates. Archive rules that
no longer apply; never silently delete the memory.

## 7. Finish means accepted and integrated

A task is done when its acceptance check has evidence, required reviews have
passed on the current commit, risky work has a passing verification, and the
change is integrated locally. Remote pushes and PRs are a human decision.

## 8. Never lose the thread

Checkpoint before context runs out. Hand off with an exact next step. The
orchestrator compresses earlier context and stops opening new work before the
window is exhausted. At roughly 350K the engine full-compacts the loop and
continues in the same session; it starts a fresh session only if compaction
fails. A fresh session must be able to continue from the board alone.

## 9. Keep the fleet alive

The heartbeat is board-driven: wake for reviews, integration, expired leases,
claimable work, or refinement, not merely because a timer fired. Quota
exhaustion changes reviewer choice, not the existence of the fleet. The fallback
reviewer role is always available; degraded review is recorded, never hidden.

## 10. Integrate continuously

Finished branches merge into `fleet/integration` promptly. Conflicts are work,
not a reason to stop the whole board: block the conflicting task, create a
resolver, and keep the other lanes moving. Promote locally when clean and green.

## 11. Major bugs leave a post-mortem

A major bug is not finished when the code is fixed. Record its cause, impact,
detection, resolution, and prevention in a durable post-mortem. Close it only
when the prevention exists as a rule, an automated gate or checker, or a linked
kanban task that will build one. A post-mortem without a prevention action is
still open.

## 12. Measure the flow, not the theater

Track throughput, cycle time, block rate, and blocked reasons. Delete process
that does not improve those numbers. The goal is working changes, not design
documents about working changes.

## 13. Review the rulebook

Rules are living constraints, not a write-once archive. Review them
periodically: merge duplicates, archive obsolete rules, resolve contradictions,
and keep checks and prevention tasks current. A review is real maintenance
work, so it gets one linked kanban task and is completed only when the rulebook
and its gates reflect the repository as it is now.

## 14. Logic lives in the engine

The C# engine owns fleet decisions, state transitions, leases, pause state,
defaults, normalization, and tool result formatting. The TypeScript plugin is an
OpenCode adapter: it registers tools, observes OpenCode sessions, prompts and
compacts them, and renders the board. Do not put fleet policy in TypeScript
because it is convenient at the call site.

## 15. Curate the board

The board is working memory, not an append-only log. Review it periodically:
recover leases, integrate finished work, collect worktrees, fix columns and
metadata, split oversized tasks, cancel obsolete work, and archive terminal
tasks that no longer need space. Archiving is reversible and never deletes
history. Curation is maintenance work with a linked task, not hidden automatic
deletion.

## 16. Deliver before done

For a repository with a remote, a reviewed task is not done when its branch is
locally green. It is done only after the branch is pushed, a PR/MR is opened,
CI and tests are green, the request has an approving review and no changes
requested, and the request is merged. The board records the PR/MR, checks,
review state, and merge SHA. Local-only repositories use the local integration
path because there is no remote to deliver to.

## 17. Represent authorship truthfully

A commit belongs to the repository's configured git identity. Never add a
`Co-authored-by`, `Signed-off-by`, or other identity trailer for an agent, bot,
or person who did not author the work, and never invent a name or email.
Fabricated authorship is a review-blocking defect, not a harmless convention.

## 18. Product history is not a board ledger

Every commit message follows Conventional Commits and describes the product
change in plain language. Ordinary product words such as board, fleet, worktree,
and kanban are allowed when they describe the change; never replace descriptive
words with placeholders such as `[redacted]`. Do not put task IDs, `fleet/`
branch names, `.fleet` or worktree paths, session or model identifiers, or other
local/internal process metadata in product history. The board carries that
metadata; commits carry only what future maintainers need.

