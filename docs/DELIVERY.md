# Delivery contract

Audience: oc-fleet users and maintainers who publish task branches or configure
remote delivery. This document defines what appears in a public pull/merge
request and what stays private in local board state.

`fleet_deliver` and `fleet_merge_pr` write to a public pull/merge request. The
public text is built from structured task fields, never by copying the internal
task body or acceptance text.

## What is public

The request title is a Conventional Commit subject derived from the task title,
with the linked remote issue reference when board sync has one. The body always
contains these sections:

- **Summary**: the same sanitized product summary used for the title.
- **Changes**: the repository-relative paths recorded in the task's `touches`.
- **Verification**: whether automated verification passed, is required, or was
  not required for the task.
- **Risk**: the task's recorded risk level described in product terms.

Merge uses the same sanitized subject for the squash commit.

## What is never public

The following stay in the ignored board state and are not copied into request
text:

- the task body and acceptance criteria;
- session identifiers and lease, checkpoint, task, board, or worktree metadata;
- branch names and local worktree paths;
- local provider and model identifiers from the gitignored `.fleet/config.json`.

Public text uses role placeholders such as primary, secondary, fallback, worker,
reviewer, verifier, and scout instead of a provider or model identifier.

## Sanitization

`PublicDelivery` composes the title and body and applies the sanitizer before
the provider command runs. It redacts, and then fails closed with
`delivery_unsafe` if any internal value survives:

- provider/model identifiers, both the values configured locally (including
  model keys under `review_models` and `agent_models` that this build does not
  map) and structural provider/team/model references with one or more
  segments, with or without a `#tag` qualifier; digits are not required;
- absolute home, temporary, workspace, application, library, system, Windows
  drive, and UNC paths;
- session identifiers and session-id labels;
- task, board, branch, worktree, kanban, checkpoint, and lease metadata;
- `.fleet` paths.

The sanitizer is not a general-purpose secret scanner. It recognizes the
identifier and path shapes listed above, plus the model values in the local
config. Repository-relative source and documentation paths are preserved so the
Changes section stays useful, and prose that does not match a covered shape is
published unchanged. Keep credentials and private details out of task titles and
touched paths rather than relying on pattern matching.

If the local config exists but cannot be read or parsed, delivery stops with
`delivery_unsafe`; an unknown model value is never published.

## Reused pull/merge requests

When delivery finds an existing request for the task branch, it replaces that
request's title and body with the freshly composed public text before recording
the delivery. An existing request without a usable number, or a failed provider
update, also fails closed with `delivery_unsafe`, so stale text is never
silently accepted.

Task authors should keep the public summary and touched paths product-focused.
Put implementation detail, credentials, and local identifiers in the task body;
that text is stored only in the ignored board database.
