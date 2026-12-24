# Optional GitHub / GitLab board sync

Audience: oc-fleet users and maintainers who want to mirror a board to a GitHub
Project or GitLab issue board. This guide covers the opt-in model,
configuration, reconciliation behavior, and safety rules.

Fleet's kanban is authoritative by default. Remote board sync is **opt-in** and
must be enabled explicitly by the user after a dry-run plan. It is never enabled
automatically, and it never deletes or overwrites unrelated remote data.

## Goals

- Mirror Fleet tasks to a GitHub Project or GitLab issue board when requested.
- Import existing remote issues only after the user reviews a plan.
- Preserve the board's meaning: a remote "Done" does not make a Fleet task done
  unless Fleet's own delivery evidence says it is done.
- Keep every remote mutation auditable and reversible.

## Non-goals by default

- No automatic board creation.
- No automatic closing or deleting of remote issues/cards.
- No writes to unlinked Fleet tasks.
- No title-based auto-matching.
- No automatic merge of remote and local history.
- No change request card import unless separately enabled.

## Configuration

`.fleet/sync/config.json`:

```json
{
  "schema": 1,
  "enabled": false,
  "provider": "github",
  "mode": "bidirectional",
  "board": {
    "owner": "acme",
    "number": 4,
    "name": "Fleet"
  },
  "mapping": {
    "backlog": "Todo",
    "ready": "Todo",
    "doing": "In Progress",
    "review": "In Review",
    "blocked": "Blocked",
    "done": "Done"
  },
  "importNew": true,
  "exportNew": false,
  "closeRemoteOnDone": false,
  "conflictPolicy": "skip"
}
```

`mode` is `import`, `export`, or `bidirectional`. The default is disabled and
read-only planning.

## State

```text
.fleet/sync/links.json
.fleet/sync/events.jsonl
.fleet/sync/state.json
.fleet/sync/sync.lock
```

A link records:

- Fleet task id
- remote item id, number, URL, board/column
- remote `updated_at`
- last successfully synced Fleet snapshot hash
- last successfully synced remote snapshot hash
- direction/status, including `active`, `remote_closed`, `stale`

Events are append-only JSON lines. No secrets are stored in state.

## Credentials

Use `GITHUB_TOKEN`, `GITLAB_TOKEN`, existing `gh`/`glab` authentication, or the
OS keychain. Never put tokens in `.fleet/sync/config.json` or logs.

## Provider transport

The C# sync core owns discovery, planning, reconciliation, state, and retries.
Providers are an implementation detail behind `IKanbanProvider`.

- GitHub: issues via `gh` JSON; Project v2 fields/items via GraphQL.
- GitLab: issues and board lists via `glab api` JSON.
- CLI output must be JSON/GraphQL, never scraped human text.
- A future SDK/HTTP transport can replace CLI writes without changing state or
  reconciliation semantics.

## Reconciliation

Every run is pull -> compare -> push, never a blind push.

For each linked item, compare three snapshots:

1. last synced Fleet snapshot
2. current Fleet task
3. current remote item

Then:

| Fleet changed | Remote changed | Action |
|---|---|---|
| no | no | no-op |
| yes | no | push mapped fields |
| no | yes | pull mapped fields |
| yes | yes | conflict; no write; create a sync-conflict task |

Remote title/body/labels/assignees/milestones are never overwritten outside the
mapped fields. Remote Done maps to Fleet Done only when Fleet can prove delivery;
otherwise it is a conflict. Local disappearance preserves the remote item.

## Scenarios

### New repository, no board

Plan reports `board_missing`; ask whether to create a dedicated Fleet board.
Never create one silently.

### Existing repository, no board, open issues

Ask whether to attach/create a board. Import open issues into `Backlog`, not
`Ready`; do not edit or close them.

### Existing board with cards

Attach read-only first, snapshot a baseline, and show exact/ambiguous/unmatched
items. Import only selected open items into `Backlog`. No moves or edits until
enabled.

### Existing Fleet tasks

Do not export unlinked tasks automatically. Require explicit links. If both
sides already have equivalent items, leave them separate unless the user
confirms a link.

### Deleted or inaccessible remote item/board

Mark links `remote_closed`/`stale`; preserve Fleet history. If the board itself
is gone, disable sync and alert. Never recreate or guess.

### Remote Done

If Fleet's delivery evidence is merged, checks green, and reviews approved, pull
Done. Otherwise record a conflict and leave the Fleet task in Review/Blocked.

## Commands

```text
fleet_sync_plan
fleet_sync_enable    { ...confirmed plan... }
fleet_sync_status
fleet_sync_now
fleet_sync_disable
```

`fleet_sync_plan` is always safe and read-only. `fleet_sync_enable` must carry
the user's confirmation. `fleet_sync_now` performs one controlled reconciliation;
the background tick should call it on a slower cadence than the 15-second board
poll, not every tick.

## Adoption stages

Sync is built to be enabled safely in stages:

1. Run a read-only discovery and plan, then import new remote items into
   Backlog.
2. Enable explicitly linked one-way export of mapped fields.
3. Enable bidirectional sync with three-way conflict detection and an outbox or
   idempotency key.

Sync ships disabled. No remote mutation occurs until the user enables a
confirmed plan.
