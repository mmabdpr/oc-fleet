# Delivery contract

Audience: oc-fleet users and maintainers who publish task branches or configure
remote delivery. This document defines what appears in a public pull/merge
request and what stays private in local board state.

`fleet_deliver` and `fleet_merge_pr` write to a public pull/merge request. The
public text is built from structured task fields, never by copying the internal
task body or acceptance text.

## What is public

The request title is a Conventional Commit subject derived from the task title,
with the linked remote issue reference when board sync has one. Ordinary product
words such as board, fleet, worktree, and kanban are allowed when they describe
the change; never replace descriptive words with placeholders such as
`[redacted]`. Generated public text also removes literal redaction markers
(`[redacted]` and `<redacted>`, in any letter case) and internal template
instructions rather than copying them into a request. The body always contains
these sections:

- **Summary**: the sanitized product summary composed from the task title. When
  a reused request keeps an existing clean maintainer-edited title but its body
  must be regenerated, the body Summary uses the freshly composed title rather
  than the preserved title.
- **Changes**: a short list of the repository-relative paths recorded in the
  task's `touches`; a path that fails sanitization (including one carrying a
  placeholder or template instruction) is omitted.
- **Verification**: whether automated verification passed, is required, or was
  not required for the task.
- **Risk**: the task's recorded risk level described in product terms.

## Body gate

The body must explain the change. `fleet_deliver` (with `delivery_body`) and
`fleet_merge_pr` reject, before any push, provider call, or squash, a body that
is empty, a placeholder such as "See pull request for details.", or only a list
of file paths and generic headings such as `## Changes`. A body needs enough
prose (`min_prose_chars`, default 80) explaining why, what, and limits; a short
path mention inside prose is accepted. A line that only repeats the request
title or the generated title (ignoring case and spacing) is not explanation and
does not count toward that minimum. The validated body is published unchanged
as the squash commit body, with the title as the separate subject; the generated
Summary/Changes template is used only when the gate is disabled and no body
exists. `fleet_deliver` also reads the live title of an existing request before
it pushes; if the provider command exits non-zero, delivery fails closed with
`delivery_lookup_failed`, before any push, retarget rebase, or saved-state
change. Malformed provider output reports `provider_failed` and also prevents
the push. The squash
subject is normalized to a Conventional Commit, and a body carrying a
placeholder or internal metadata is never published. The rejection reason says
how to fix it;
rewrite the body from the real diff and retry. An existing request whose body
fails the gate is rewritten on reuse. `fleet_init` seeds a prevention rule for
new projects.

Configure it in `.fleet/config.json` (see `config/fleet.example.json`):

```json
"delivery_body": {
  "enabled": true,
  "placeholder_patterns": [],
  "path_patterns": [],
  "min_prose_chars": 80
}
```

`enabled: false` turns the gate off. Non-empty pattern lists (case-insensitive
regular expressions) replace the built-in defaults; invalid expressions are
ignored.

Merge uses the request's resolved public title for the squash commit: the
preserved clean title when the request already has one, otherwise the freshly
composed sanitized subject.

## What is never public

The following stay in the ignored board state and are not copied into request
text:

- the task body and acceptance criteria;
- session identifiers and lease or checkpoint metadata;
- task IDs (such as `T-0042`), `board-7` and `fleet-12` identifiers, `fleet/`
  branch names, and `.fleet` or local worktree paths;
- local provider and model identifiers from the gitignored `.fleet/config.json`.

Public text uses role placeholders such as primary, secondary, fallback, worker,
reviewer, verifier, and scout instead of a provider or model identifier.

## Sanitization

`PublicDelivery` composes the title and body and applies sanitization before
the provider command runs. It removes recognized internal values, literal
placeholder markers, and the legacy intended-touches template instruction from
generated public text, and then fails closed with `delivery_unsafe` if any
internal value survives. Public text never contains a literal placeholder such
as `[redacted]` or `<redacted>` in any letter case: a task title that already
carries one has it removed before publication, and a task title that contains a
recognized internal value has that value removed. The sanitizer recognizes:

- provider/model identifiers, both the values configured locally (including
  model keys under `review_models` and `agent_models` that this build does not
  map) and structural provider/team/model references with one or more
  segments, with or without a `#tag` qualifier; digits are not required;
- absolute home, temporary, workspace, application, library, system, Windows
  drive, and UNC paths;
- session identifiers and session-id labels;
- task, board, and fleet identifiers (such as `T-0042`, `task-12`, `board-7`,
  and `fleet-12`) and `fleet/` branch names;
- `.fleet` paths.

The sanitizer is not a general-purpose secret scanner. It recognizes the
identifier and path shapes listed above, plus the model values in the local
config. Repository-relative source and documentation paths are preserved so the
Changes section stays useful; a path that merely contains a fleet component (for
example `docs/fleet/guide.md`) is preserved, while a token that begins with the
`fleet/` branch prefix is redacted. Prose that does not match a covered shape is
published unchanged, so ordinary product words such as board, fleet, worktree,
and kanban are never turned into placeholders. Keep credentials and private
details out of task titles and touched paths rather than relying on pattern
matching.

If the local config exists but cannot be read or parsed, delivery stops with
`delivery_unsafe`; an unknown model value is never published.

## Stacked children and cancelled parents

A child task that depends on or is parented to another task is delivered as a
stacked request against the parent branch. When that parent task is cancelled,
the parent is treated as absent: delivery rebases only the child's own commits
(everything above the recorded stack base) onto the configured base branch,
pushes with a lease, saves the unstacked state, and then moves the request
base. The parent branch is never rewritten, and the parent's commits are not
published through the child.

- An explicit base branch override on the child still wins; no rebase happens.
- The cut point is the recorded stack base, falling back to the parent's last
  delivered head. If neither exists, or the cut point is not an ancestor
  of the child head, delivery fails before any rewrite or push.
- The push uses a lease pinned to the remote branch tip that was read. That tip
  must be a head the fleet reviewed or produced; any other remote commit is
  refused (`delivery_remote_changed`) rather than overwritten.
- The retargeted state is saved before the provider edit, so a failed edit is
  retried without rebasing again. Until the edit succeeds, the old base is kept
  as unconfirmed: a rerun or a merge retries the edit first, and the merge is
  refused if it still fails.
- A cancelled parent is left even when another live dependency becomes the
  planned parent: the child is rebased onto that parent's branch instead.
- A deleted parent, a parent whose request closed without merging, or a parent
  that is done or blocked without a merged request still refuses delivery. The
  merge step also refuses a cancelled parent and asks for a refresh first.

## Reused pull/merge requests

When delivery finds an existing request for the task branch, it reads that
request's current public title and body and preserves each field that is
already clean. Clean maintainer edits therefore survive a delivery rerun,
refresh retarget, and merge instead of being replaced by newly generated text.
A missing title or body, text containing an internal value, a literal
placeholder in any letter case, or the legacy intended-touches template
instruction in any letter case is replaced with freshly composed public text.
A base change is applied independently, so a clean request can still move to
its target base without rewriting its text.

An existing request without a usable number, or a failed provider update, also
fails closed with `delivery_unsafe`, so stale text is never silently accepted.

Task authors should keep the public summary and touched paths product-focused.
Put implementation detail, credentials, and local identifiers in the task body;
that text is stored only in the ignored board database.
