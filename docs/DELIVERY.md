# Delivery contract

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

- provider/model identifiers, including the local values configured for review
  and agent roles and structural provider/model references;
- absolute home, temporary, workspace, and Windows drive paths;
- session identifiers and session-id labels;
- task, board, branch, worktree, kanban, checkpoint, and lease metadata;
- `.fleet` paths.

Task authors should keep the public summary and touched paths product-focused.
Put implementation detail, credentials, and local identifiers in the task body;
that text is stored only in the ignored board database.
