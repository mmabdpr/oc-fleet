# Project glossary (ubiquitous language)

A fleet project can keep a glossary: the shared vocabulary its code, tests,
documentation, and commits must use. Each entry names one canonical term, defines
it, and lists the aliases the project avoids. Keeping one word per concept lets
humans and agents read each other's work without translating.

## Storage

The glossary is durable fleet state in `.fleet/glossary.json`, next to the rules
file. `fleet_init` creates it empty when it is missing and never overwrites an
existing one. The file is included in fleet backups and restores.

Each term records:

| Field | Meaning |
| --- | --- |
| `term` | Canonical name. Unique ignoring case and repeated whitespace. |
| `definition` | What the term means in this project. |
| `aliases` | Words to avoid in favor of the term. |
| `scope` | Paths the term applies to. Empty means the whole project. |
| `status` | `active` or `archived`. |

A term or alias may not collide with another active term or alias, and a term
cannot list its own name as an alias. Archived terms are kept for history and
never block new terms.

## Tools

Reads never change state:

- `fleet_glossary` lists active terms. Pass `touches` to get only global terms
  and terms whose scope overlaps those paths, or `include_archived` for all.
- `fleet_glossary_show` returns one term by name.

Writes go only through these commands:

- `fleet_term_add` adds a term with its definition, aliases, and scope.
- `fleet_term_update` changes the definition, aliases, or scope; `active: true`
  restores an archived term.
- `fleet_term_archive` retires a term. Terms are never deleted.

## Viewing the glossary

The board GUI (popup and side panel) opens a read-only glossary
from **Fleet actions → Open glossary**. It lists the active terms, ordered by
name, each with its definition and the aliases to avoid. In the terminal UI,
run `/fleet glossary` for the same list. Both views load the terms through the
`fleet_glossary` query, refresh with the board, and show explicit loading, empty,
or error states instead of a blank list. Neither view can add, change, or archive
a term; use the write commands below for that.

## How agents use it

The orchestrator loads the applicable terms for a task and includes them under a
`GLOSSARY:` heading in the architect, worker, reviewer, and verifier briefs.
Workers use the canonical terms in code, tests, commit messages, and docs.
Reviewers report a banned alias or an undefined domain term as an S2 finding.

## Seeded vocabulary

The glossary ships with the terms below, so reviews and follow-up renames have
one reference. Aliases are words to avoid in prose, comments, and documentation
in favor of the canonical term. Public names that already exist (tool names,
configuration keys, stored values, error codes, command ids) are exempt from the
alias rule and are kept for compatibility; see the decisions that follow.

| Canonical term | Meaning | Aliases to avoid |
| --- | --- | --- |
| board | Local task store of a workspace and the source of truth for task progress | kanban file, task list |
| orchestrator | Role that plans, routes, and integrates work and never implements tasks | coordinator, manager, team lead |
| Fleet loop | Background orchestrator session that runs ticks | background loop, fleet loop session, fleet session, fleet chat |
| workspace | Directory a fleet is initialized in (wire and log field: `root`) | working directory |
| repository | The git repository a workspace sits in | |
| in progress | Status of a claimed task being worked on (stored value: `doing`) | in-progress |
| base branch | Branch task branches start from and merge into | base ref, integration base |
| change request | Provider-neutral pull request or merge request | PR, MR |
| rule kind | Category of a rule: requirement, policy, convention, prevention | forbidden (reads as policy for one release) |
| skill | Repository-tracked, Markdown-only OpenCode capability at `skills/<id>/SKILL.md`, installed globally and loaded through the host `skill` tool | |
| role | A job in the fleet (orchestrator, architect, worker, reviewer, verifier, scout) | |
| agent | Prompt file that implements a role | |
| worker | Role that implements one task in one worktree | |
| scout | Read-only investigation role | |
| verifier | Role that re-runs acceptance checks and records PASS or FAIL | |
| reviewer role | Ranked reviewer tier: primary, secondary, fallback | |
| architect decision | Design recorded on a task before implementation | |
| touches | Paths a task is expected to change | |
| tick | One orchestrator pass over the board | |
| lease | Time-limited ownership of a claimed task | |
| claim | Taking a ready task and starting its lease | |
| checkpoint | Progress note with the next exact step | |
| quota stop | Request to retire a loop session whose model quota is exhausted | |
| quota stop intent | Journaled, correlated request to retire one named loop session after a quota stop; pending until acknowledged | |
| handoff | Returning a task to ready so another worker resumes | |
| assumption | Reversible choice recorded with its reason | |
| postmortem | Record of a major bug and its prevention | |
| prevention | Durable rule, test, or gate that stops a bug returning | |
| quota wait | Task parked because model quota is exhausted | |
| stage | Step in a task's life, such as ready or review | |
| effort | Reasoning level for a role's run | |
| foreign work | Uncommitted changes the fleet did not make | |
| thin vertical slice | Smallest end-to-end change that fits one task | |
| severity | Seriousness of a review finding (S1, S2) | |
| owner liveness | Whether a claimed task's owner session is alive | |
| disposition | Recorded outcome for a finding or blocked task | |
| integrate | Merge reviewed branches into the local base branch | |
| deliver | Push a branch and open its change request | |
| delivery | State of a task's change request | |
| mutation gate | Opt-in submit gate that seeds deterministic mutants on added C# production lines and rejects a submit on a surviving mutant or an untrustworthy verdict | |
| mutant | One deterministic fixed-operator change to a single added production line, applied in an isolated fixture copy and classified as killed, discarded, or survived | |

## Convention decisions

Each decision names the canonical term, the reason, and the compatibility note.
Renaming any public name listed here is a separate change that must add a
deprecated alias first; these decisions only fix the vocabulary.

### Status term

- **Decision:** the canonical term is **in progress**. Prose, labels, and
  prompts say "in progress", not "in-progress" or "doing".
- **Reason:** one word was in use for one state across the stored value, an
  error code, UI labels, and docs.
- **Compatibility:** the stored status value and configuration key `doing`, and
  the `not_in_progress` error code, are kept. The error is also emitted under the
  status name `task_not_in_progress` for at least one release; the old code
  stays primary.

### Base branch versus base reference

- **Decision:** the canonical term is **base branch**. `base_ref` names the same
  concept and is a deprecated alias.
- **Reason:** two keys described the integration base; one term removes the
  ambiguity.
- **Compatibility:** both configuration keys remain accepted. `base_ref` is not
  merged into `base_branch`: it is a resolved-ref candidate tried when the base
  is resolved, so treating it as the same key would change behavior. Neither key
  is removed or rewritten.

### Pull request versus merge request

- **Decision:** the canonical provider-neutral term is **change request**. Say
  "pull request" or "merge request" only when naming GitHub or GitLab.
- **Reason:** both providers are supported, and a provider word in neutral text
  misleads users of the other.
- **Compatibility:** tool names containing `pr`, such as `fleet_merge_pr`, are
  kept permanently, because agents call them by name. The neutral tool
  `fleet_merge_change_request` does the same thing; both names send the same
  request to the engine, and `fleet_merge_pr` is never deprecated.

### Rule kind "forbidden"

- **Decision:** `forbidden` is not a rule kind. The kinds are requirement,
  policy, convention, and prevention; a prohibition is a policy, or a prevention
  when it comes from a bug.
- **Reason:** the UI offered a value the engine does not accept.
- **Compatibility:** a stored or previously submitted `forbidden` value reads as
  policy for one release; the read never rewrites the stored file, and new rules
  are written only with the four kinds. The UI option has been replaced by the
  four kinds. See the rule kind migration note in [INSTALL.md](INSTALL.md).

## Wire-name decisions

These decisions fix the meaning of existing public names. No name is renamed;
each says which concept a wire or configuration name carries and which word to
use in prose.

### `doing` versus in progress

- **Decision:** `doing` is the stored status and configuration value; "in
  progress" is the prose term.
- **Compatibility:** the wire value is kept unchanged.

### `base_branch` versus `base_ref`

- **Decision:** `base_branch` is the configured branch task branches start from
  and merge into. `base_ref` is a reference to resolve to a commit, such as a
  specific base revision; neither is a prose term, which is "base branch".
- **Compatibility:** both keys remain accepted and keep their separate
  meanings; neither is an alias of the other.

### Agent versus role

- **Decision:** a role is the job; an agent is the prompt file that implements
  it. The configuration key `agent_models` selects models per agent and is not
  renamed.
- **Compatibility:** `agent_models` and `review_models` keep their names.

### Integrate versus promote

- **Decision:** "integrate" merges reviewed branches into the local base branch.
  "promote" is the optional step that advances the base branch afterwards, which
  `fleet_integrate` exposes as its `promote` option. Prose uses "integrate" for
  the merge.
- **Compatibility:** the tool name and option are kept.

### `root` versus workspace

- **Decision:** the `root` wire and log field holds the workspace path. Prose
  says "workspace".
- **Compatibility:** the field name is kept.

### Orchestrator versus coordinator

- **Decision:** the canonical term is **orchestrator**; "coordinator" is an alias
  to avoid.
- **Reason:** project rules, the README, and most agent prompts already say
  orchestrator.
- **Compatibility:** the key-binding command id `oc-fleet.board.coordinator`
  stays registered as an unbound alias, and the log action `open_coordinator` is
  unchanged. Internal names, ports, and labels use "orchestrator".

### Overloaded tool names

- **Decision:** three public tools were renamed so each name says what it
  does: `fleet_delivery` is now `fleet_delivery_refresh` (it refreshes the
  state of a change request and can rebase and force-push a stacked child, so
  it is a command), `fleet_attach` is now `fleet_bind_session` (it binds a
  session id to a claimed task and is unrelated to file attachments), and
  `fleet_recover` is now `fleet_recover_leases` (it recovers expired leases
  and is unrelated to model recovery).
- **Compatibility:** the old names remain registered as deprecated aliases for
  at least one release and call the same handler. See the tool rename note in
  [INSTALL.md](INSTALL.md).

### Hygiene pass

- **Decision:** the periodic maintenance task that keeps task columns and
  metadata clean is called the **hygiene pass**, not a board review. The tools
  are `fleet_hygiene_pass`, `fleet_hygiene_pass_status`, and
  `fleet_hygiene_pass_complete`.
- **Reason:** "board review" read as a review of a task, which is a different
  step.
- **Compatibility:** `fleet_board_review`, `fleet_board_review_status`, and
  `fleet_board_review_complete` remain registered as deprecated aliases for at
  least one release and call the same handlers. See the tool rename note in
  [INSTALL.md](INSTALL.md).

### List, show, and write tool names

- **Decision:** the existing convention is kept as is. Tools that read many
  items use a plural noun (`fleet_rules`, `fleet_glossary`, `fleet_postmortems`),
  tools that read one item use `_show` (`fleet_rule_show`,
  `fleet_glossary_show`, `fleet_postmortem_show`), and tools that change state
  use an action verb in the name (`fleet_term_add`, `fleet_rule_update`,
  `fleet_postmortem_close`). No existing tool is renamed.

### Remote board sync parameter

- **Decision:** sync tools take the remote project board as `remote_board`, so
  it is not confused with the local board.
- **Compatibility:** `board` is still accepted with the same shape. Giving
  both with different values is rejected with an error; giving both with equal
  values is accepted.

### Subagent

- **Decision:** "subagent" is not a separate glossary term. It names a host
  mechanism (an agent mode and a tool that starts a child session), not a fleet
  role. Describe work by its role (worker, reviewer, architect, verifier, scout)
  and use "subagent" only for that mechanism.
- **Reason:** the word appeared as a synonym for several roles, which hid which
  role was meant.
- **Compatibility:** agent mode values and the `subagent` tool name belong to
  the host and are unchanged.
