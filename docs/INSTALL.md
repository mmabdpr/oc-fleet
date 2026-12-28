# Local installation

Audience: oc-fleet users and contributors installing, updating, backing up, or
troubleshooting the local OpenCode plugin and engine.

The repository checkout is for development only. The OpenCode plugin that
actually runs must be a local release installed outside the checkout, so a
branch switch, worktree removal, or uncommitted edit cannot change the running
plugin.

## Install a local release

Install or update a local release by running this from the repository root:

```sh
./install.sh
```

The script is repeatable and performs the full local release/install:

1. Publishes the C# engine to `artifacts/engine`.
2. Verifies the zero-build Psychoscript GUI package (`plugin/gui/plugin.toml`,
   `plugin/gui/*.js`, and `plugin/boundary-manifest.json`). The package export
   `./gui-experimental` must resolve to `./gui/plugin.toml`; every GUI module
   must be plain CommonJS source that compiles without a build step; and the
   boundary manifest must classify each packaged module exactly once.
3. Packages the version from `plugin/package.json` as
   `artifacts/releases/oc-fleet-<version>/` with a matching
   `artifacts/releases/oc-fleet-<version>.tar.gz` archive. The release contains
   the plugin sources, the zero-build Psychoscript GUI manifest and modules, the
   boundary manifest, production dependencies, the published engine, the agent
   prompts, and a `RELEASE.json` version marker. If an archive
   for the same version already exists, it is kept as
   `oc-fleet-<version>-<timestamp>.tar.gz` before the new archive is written.
   The staged `package.json` is stamped with the build, so the installed
   version reads `<version>+<short-hash>` (for example `0.8.23+3b8fd2b`), or
   `<version>+<short-hash>-dirty` when the checkout has uncommitted changes. The
   hash comes from `git rev-parse --short HEAD`; the tracked
   `plugin/package.json` is never modified, and archive and directory names keep
   the unstamped version. Set `OC_FLEET_BUILD_STAMP` to override the suffix, for
   example in an automated build. Outside a git checkout no suffix is added. The
   installer prints the stamped version when it finishes, `./install.sh --verify`
   compares the installed plugin against the stamped checkout version, and the
   Fleet board header in the GUI and TUI shows the same value
   (`plugin 0.8.23+3b8fd2b · engine … · protocol …`), so you can confirm which
   commit is loaded. The plugin also records a `plugin.started` log event at
   startup; its `plugin_version` attribute uses the log token form, where `+`
   becomes `_` (`0.8.23_3b8fd2b`).
4. Replaces the installed plugin, engine, agent prompt, and skill copies under
   the standard local locations below, and stores the release archive in the
   local oc-fleet data directory. Each new copy is prepared outside OpenCode's
   plugin discovery directory. The previous copy is kept until the new one is
   renamed into place and is restored if the swap fails; staging and backup
   directories are removed on failure, so discovery never sees a staging or
   partial duplicate plugin.
5. Links the installed agent prompts into the OpenCode config `agents/`
   directory and the installed skills into the config `skills/` directory as
   `skills/fleet-*/SKILL.md`, refuses non-symlink collisions at those managed
   link paths, prunes links to prompts or skills that are no longer installed,
   and removes obsolete `fleetctl`/`fleetd` symlinks from earlier installations.

`install.sh` never edits `opencode.json(c)`, changes the default agent, or
touches an existing board. It requires .NET SDK 11.0.101 and Node.js 25+/npm
11+. The repository pins that exact SDK in `global.json` with roll-forward
disabled, so install 11.0.101 from the official .NET downloads and verify it
appears in `dotnet --list-sdks` before running `install.sh`; hosts with a
different 11.0.x SDK fail fast.

### Model routing

The installed plugin reads agent models from the project's ignored
`.fleet/config.json`, copied from `config/fleet.example.json`. The
`agent_models` section is the single source of truth for the `fleet`,
`fleet-loop`, `worker`, `verifier`, and `scout` agents: the plugin passes the
configured `fleet-loop` model into the Fleet loop and applies the
other role models to the installed agent definitions. Values use
`provider/model` with an optional `#variant` suffix. `review_models` continues
to supply the `primary`, `secondary`, and `fallback` reviewer roles. Public
agent prompts stay model-free, and a missing or invalid `agent_models` entry
fails the next tick with a clear configuration error instead of falling back to
the host default. Reviewer and architect effort variants are chosen per task
from `effort_levels` and `effort_pins`; see [EFFORT.md](EFFORT.md).

#### Reviewer quota probe

When `quota_probe` is omitted or set to `["builtin"]`, the fleet runs one model
listing through the configured OpenCode executable (`opencode_bin`) in the
repository root and matches whole trimmed output lines against the configured
primary and secondary `review_models` IDs. A listed model is eligible; an
unlisted model is excluded; the fallback role stays the reserve. The listing
shows that a reviewer model is available to OpenCode, not how much usage
remains: usage exhaustion is handled by the existing launch-failure fallback.
`quota_status_keys` is ignored by the built-in probe. A timeout, non-zero exit,
or launch failure never yields a healthy result.

A custom argv still runs as before and must print the JSON report described by
`quota_status_keys`. An empty list disables probing.

Configurations that still name the retired `quota-check.py` script are migrated
to the built-in probe in memory when loaded; the file on disk is never
rewritten. Exactly these four argv shapes are migrated (script and
interpreter names are compared by file name, ignoring case, with either path
separator):

- `["<path>/quota-check.py"]`;
- `["<interpreter>", "<path>/quota-check.py"]`;
- `["env", "<interpreter>", "<path>/quota-check.py"]`;
- `["<launcher>", "<path>/quota-check.py", "--gate", "intermediate", "--diagnostic", "--json"]`,
  the exact argv earlier versions of the fleet wrote as the default.

The interpreter is `python`, `python3`, `python3.N` (for example `python3.12`),
`py`, or `py.exe`. Any other argv is treated as a custom probe and still runs
unchanged. That includes extra arguments, interpreter or `env` options (such as
`-u`, `-S`, `--`, or `-c`), and other wrappers (for example `uv run`). If you
use any such form around the retired script, set `quota_probe` to `["builtin"]`
explicitly. Plans are cached for `quota_cache_seconds`, so a changed probe
takes effect when the cache expires or when a refresh is requested. Deploy the
CLI and the engine together so both use the same probe.

#### Precedence over OpenCode model pins

`.fleet/config.json` `agent_models` always wins. OpenCode user-level
configuration (the `opencode` directory under the XDG config home, or the
directory named by `OPENCODE_CONFIG_DIR`) and the project `opencode.json[c]`
may also pin a model for a fleet agent, but those pins never override the fleet
config: the plugin rewrites the agent model from `agent_models` every time.
A competing pin that names a different model is reported as a conflict,
together with the file it came from, by `fleet_models` and `fleet_doctor`, and
`fleet_quota` lists it among its configuration errors. An unparseable OpenCode
configuration file is reported the same way instead of being ignored, so the
effective model is never guessed. Remove the pin, or set it to the same model
as `agent_models`, to clear the report. Models are compared as exact
`provider/model[#variant]` strings, so a pin of the same base model without the
configured `#variant` is still reported as a conflict.

The scanned sources are, in order: `opencode.jsonc` and `opencode.json` in the
user-level directory described above, the same two files in
`OPENCODE_CONFIG_DIR` when set, and the same two files in the project root. Only
`agent.<name>.model` for the fleet agents is read. `fleet_doctor` reports the
result as the `agent_model_overrides` check; an unreadable file (parse error,
I/O error, or denied access) fails that check with the file path.

#### Model changes and recovery

Editing `agent_models` takes effect for newly placed sessions. An already
running loop session keeps the model it was created with until recovery runs.
Two built-in tools handle the change without reinstalling the plugin or
restarting OpenCode:

- `fleet_models` reports the live loop model, the configured loop model,
  whether they match, and the exact next step. It is read-only.
- `fleet_model_recover` reapplies the configured `fleet`, `worker`, `verifier`,
  and `scout` agent models and moves the live loop onto the configured
  `fleet-loop` model.

When the host exposes a session model API, recovery retargets the running loop
session in place. Otherwise it creates one replacement with the configured loop
model, moves loop tracking to it, and archives the previous session. The board,
checkpoints, rules, and configuration live in the project's `.fleet` data and
are not touched. Recovery is idempotent and safe under concurrent calls:
concurrent invocations share one in-flight recovery, a matching loop is a no-op,
and a retirement failure is reported with the replacement session still
tracked. If the host cannot reapply an agent definition without a reload, the
result reports `reload_required` with the reload step instead of silently
keeping the old model. A missing or invalid `agent_models` entry fails closed
before any session change; the fleet never falls back to the host default.

#### Live configuration reload

Edits to `.fleet/config.json` apply without restarting OpenCode. The engine
hashes the config text (decoded, then re-encoded as UTF-8, so a byte-order mark or encoding-only change does not count as an edit) at every request, tick, and tool call, and
publishes a validated snapshot in memory. Each operation pins one snapshot, so
board, quota, and routing reads within a single operation never see two
different configurations.

An invalid or unreadable edit is rejected: the last accepted snapshot stays in
force, and `engine.config.reload_rejected` (with a reason code only) is logged
once for that text; the plugin warns once with `config_reload_rejected`. A
valid edit logs `engine.config.reloaded` once with its revision. Fixing the file
is picked up on the next request; restoring the exact bytes of the last
accepted file clears the rejection without a new revision. A file that stays
unreadable (for example a permission error) is reported once, not on every
request. The plugin warning carries only the reason code (`invalid_config` or
`unreadable`), never parser text. A cold start with an invalid file still fails
with the validation error, and that rejection stays pinned for the whole dispatch even if the file is repaired mid-request; config-independent methods such as `ping` still proceed. The plugin and the engine observe the file independently, each on its own read, so the single-snapshot guarantee holds within one engine operation only; an edit made between a plugin read and an engine read can be seen by one side a moment before the other. The plugin applies the same accept or reject rule as the engine: it decodes the file bytes like the engine (a byte-order mark is stripped and UTF-16 or UTF-32 marks are honored), reads JSON with comments and trailing commas, validates every occurrence of a repeated or case-different key, and lets the last occurrence win. An edit the engine rejects (for example `owner_idle_grace_minutes` of 0, an out-of-range integer, or malformed JSON) keeps the last good routing. A config the engine accepts but that carries no usable routing (the file removed, or `agent_models` absent, null, or incomplete) fails closed, as the engine falls back to defaults for it; the plugin reports the missing section instead of keeping stale models. Shared acceptance vectors keep the two in step. Raw configuration content and model identifiers are
never logged.

A valid edit reaches the next request on every consumer: board policy (leases, retry limits, worktree locations, delivery gates) is rebound in place without reopening the board database, and a cached quota plan is reused only when it was built under the same review models, status keys, and probe command, so an edit to those settings forces a fresh probe instead of serving a stale reviewer choice. Cache files written before this behavior carry no settings identity and are treated as misses.

Delivery sanitization is the one fail-closed exception: it rereads the live config text so every configured model value is scrubbed from public delivery text, and a read failure aborts the delivery instead of publishing unsanitized text.

Reload never changes running sessions. When the live loop model differs from
the accepted `fleet-loop` entry, `fleet_status` adds a `loop_model` notice with
the next step; run `fleet_model_recover` to apply it.

After installing, confirm that the active local installation matches the
checkout you built from:

```sh
./install.sh --verify
```

`--verify` is read-only. It checks the installed Psychoscript GUI package,
rejects unexpected top-level entries in the installed plugin folder (such as a
leftover duplicate runtime directory), compares the installed plugin metadata,
boundary manifest, `src/`, and zero-build `gui/` files with the checkout,
confirms the installed release archive exists, compares the installed skills
with `skills/`, confirms every managed `skills/fleet-*/SKILL.md` link points to
the installed skill, and compares the installed engine with `artifacts/engine`
when that build output is present. When
`artifacts/engine` is absent it prints a note that engine comparison was
skipped. It exits non-zero with a reinstall
hint when the installed plugin package, files, archive, skills, skill links, or
engine are stale or incomplete, so an older GUI or engine cannot silently keep
running after a fix lands. It requires Node.js plus the standard `diff` and
`cmp` utilities; it does not need the .NET SDK or npm, and it never stages,
removes, or writes files.

### Peak-hour auto-pause

`.fleet/config.json` may set `peak_hour_auto_pause` to `true` to pause
automatic ticks on UTC weekdays from 01:00 up to 04:00 and from 06:00 up to
10:00 (in fixed Eastern Standard Time, 20:00-23:00 the previous day and
01:00-05:00). The option is off by default; `false` or removing the key rolls it
back. An object form customises `days` and `windows`. Manual pauses take
priority, and forced ticks and in-flight work are unaffected. See
[Loop pause and resume](loop-pause-resume.md#peak-hour-auto-pause) for the exact
schedule and behaviour.

## Standard locations

| Artifact | Standard location |
| --- | --- |
| Plugin | `${XDG_CONFIG_HOME:-$HOME/.config}/opencode/plugins/oc-fleet` (or `$OPENCODE_CONFIG_DIR/plugins/oc-fleet` when set) |
| Engine | `$HOME/.local/share/oc-fleet/engine` |
| Agent prompts | `$HOME/.local/share/oc-fleet/agents` |
| Agent links | `${XDG_CONFIG_HOME:-$HOME/.config}/opencode/agents/` (or under `$OPENCODE_CONFIG_DIR`) |
| Skills | `$HOME/.local/share/oc-fleet/skills` |
| Skill links | `${XDG_CONFIG_HOME:-$HOME/.config}/opencode/skills/fleet-*/SKILL.md` (or under `$OPENCODE_CONFIG_DIR`) |
| Installed release archive | `$HOME/.local/share/oc-fleet/releases/oc-fleet-<version>.tar.gz` |
| Build release archive | `artifacts/releases/oc-fleet-<version>.tar.gz` in the checkout |

OpenCode discovers package directories under the global plugin directory. Keep
the explicit entry in the global config as well so the installed package is
selected consistently by the TUI and desktop app. The installed plugin directory
contains `package.json`, `src/`, `gui/` (zero-build Psychoscript modules and
`plugin.toml`), and `boundary-manifest.json`.

The installer prepares temporary staging and backup directories under the
OpenCode config directory (for the plugin) and the oc-fleet data directory (for
the engine and prompts). It never stages under `plugins/`; every temporary
directory is removed after a successful swap or on failure, and stale staging
directories from an interrupted earlier install are removed at startup.

## Installed agents and design routing

For fleet skills, see [SKILLS.md](SKILLS.md). `install.sh` installs the fleet
skills `fleet-testing`, `fleet-cqrs`, and `fleet-ui-design` under
`$HOME/.local/share/oc-fleet/skills` and links them into OpenCode global
discovery as `skills/fleet-*/SKILL.md`, where `$config_dir` is the OpenCode
config directory from [Standard locations](#standard-locations). All seven
fleet prompts add the `skill` permission for `fleet-*` resources: worker and reviewer retain
`skill *` access with `*browser*` and `computer-use*` denies, while architect,
verifier, and scout allow only `fleet-*` skills. OpenCode registers skill
sources from lowest to highest precedence: built-in skills, `.claude/skills`,
`.agents/skills`, global config skills (`$config_dir/skills`), project
`.opencode/skills`, and explicit `skills` entries in `opencode.json(c)`; a later
source wins. Run `./install.sh`, then `./install.sh --verify`, then reload
OpenCode with `/reload` or restart the OpenCode service. Rollback reinstalls a
previous release or runs `./uninstall.sh`, which removes managed `fleet*.md`
agent links and `skills/fleet-*/SKILL.md` skill links while preserving user
agents, user skills, custom links, configuration, and installed data. See
[SKILLS.md](SKILLS.md) for the full catalog, triggers, permissions, precedence,
and rollback notes.

`install.sh` installs every prompt in `agents/*.md` and links it into the
OpenCode config `agents/` directory. It refuses to install when a required
prompt is missing from the packaged release. The installed prompts are:

| Prompt | Role |
| --- | --- |
| `fleet.md` | Foreground orchestrator: board operations, dispatch, review, integration, and delivery. |
| `fleet-loop.md` | Background orchestrator with the same coordination boundary. |
| `fleet-architect.md` | Read-only architect: one concise design decision per task before implementation. |
| `fleet-worker.md` | Implements one task in an isolated worktree. |
| `fleet-reviewer.md` | Read-only risk-based review. |
| `fleet-verifier.md` | Runs acceptance commands and reports PASS or FAIL. |
| `fleet-scout.md` | Read-only investigation and evidence gathering. |

The architect runs before a task's first worker dispatch. A retry or
re-dispatch with unchanged acceptance criteria and `touches` reuses the
recorded decision; a refine, a review `BLOCK` that changes the scope, or new
evidence that changes the scope makes it stale and runs the architect again.
For each task it returns either a short design decision covering constraints,
boundaries and ports, the CQRS read/write split, test kinds, risks, rollout,
and open questions, or an explicit no-design-needed decision with a reason.
The orchestrator records that decision on the task and passes it to the worker
and reviewer briefs. The worker implements against it and refuses to implement
without a valid decision; the reviewer checks the diff against it. The
architect never edits product code or tests, runs tests, writes the board, or
delegates.

The engine enforces the architect reply contract when the orchestrator records a
decision through `fleet_checkpoint` with a note that starts with
`ARCHITECT DECIDED`. A decision is rejected with exact, actionable errors
unless it is at most 40 lines and 3600 characters, starts with
`DECISION: <token>` (`DESIGN`, `NO_DESIGN_NEEDED`, `SPLIT`, or
`NEEDS_DECISION`), has a non-empty `WHY:`, has `BOUNDARIES/PORTS:` and a
`CQRS:` section with `Read:` and `Write:` lines when it is a `DESIGN`, holds no
pipe-separated choice list or unresolved `<...>` placeholder, and ends with
`STATUS: DONE`. The limits live in one constant in the engine. A decision that
was shortened by hand must carry `(TRIMMED BY ORCHESTRATOR` on the
`ARCHITECT DECIDED` line; that flag exempts it from the size limits only. Other
checkpoint notes are unchanged. The 3600-character limit was chosen after
measuring recorded decisions: the longest was about 2500 characters and 22
lines, so the limit leaves headroom for a full `DESIGN` decision.

Architect model routing reuses the reviewer hierarchy from the local
`.fleet/config.json`: the configured `review_models` primary, secondary, and
fallback roles. The orchestrator selects a healthy primary role first, then the
secondary role, and uses the fallback role when the smart roles are exhausted
or unavailable, exactly as it does for reviewers. `agent_models` routes only
the fleet, fleet-loop, worker, verifier, and scout roles; the plugin does not
apply an architect entry there. If no reviewer-grade model is available, the
orchestrator fails closed and blocks the task instead of using a host default.
Keep every provider and model identifier in the gitignored local config; the
repository templates use role placeholders only.

### Rule kind migration

The rule kinds are `requirement`, `policy`, `convention`, and `prevention`. Earlier
UI builds offered a fifth option, `forbidden`, which the engine never accepted.
For one release, a stored or submitted `forbidden` kind reads as `policy`:
listing or showing a rule projects it in memory and never rewrites
`.fleet/rules.json`, and adding or updating a rule with `forbidden` stores
`policy`. The word "forbidden" is therefore no longer shown for such rules. To
make the change active, run `./install.sh`, then reload OpenCode. Rolling back
means reinstalling the previous release.

### Tool rename migration

Three tools have clearer names. The old names remain as deprecated aliases for
at least one release; both names send the same request to the engine and return
the same result.

| Old name | New name | Purpose |
| --- | --- | --- |
| `fleet_delivery` | `fleet_delivery_refresh` | Refresh change request CI, review, and mergeability state; may rebase and force-push a stacked child |
| `fleet_attach` | `fleet_bind_session` | Record the session id executing a claimed task |
| `fleet_recover` | `fleet_recover_leases` | Recover expired leases |

Prefer the new names in agent prompts and scripts. To make the change active,
run `./install.sh`, then reload OpenCode. Rolling back means reinstalling the
previous release.

#### Hygiene pass, change request, and remote board names

Three more tools follow the glossary terms. The old names remain as deprecated
aliases for at least one release.

| Old name | New name | Purpose |
| --- | --- | --- |
| `fleet_board_review` | `fleet_hygiene_pass` | Create or reuse the periodic hygiene pass task |
| `fleet_board_review_status` | `fleet_hygiene_pass_status` | Read whether a hygiene pass is due |
| `fleet_board_review_complete` | `fleet_hygiene_pass_complete` | Mark the hygiene pass complete |

`fleet_merge_change_request` is the provider-neutral name for
`fleet_merge_pr`. Both are permanent: `fleet_merge_pr` is not deprecated and
will not be removed.

The sync tools (`fleet_sync_plan`, `fleet_sync_enable`) take the remote project
board as `remote_board`. The older `board` parameter is still accepted. Passing
both with different values returns an error; pass only `remote_board`.

List, show, and write tool names keep their existing convention and are not
renamed. Existing installs keep working unchanged; run `./install.sh` and reload
the host to get the new names. Rolling back means reinstalling the previous
release.

### Config key and error code migration

Two configuration keys have deprecated aliases that load with the same meaning:

| Deprecated key | Canonical key |
| --- | --- |
| `integrate_dir` | `integration_dir` |
| `integrate_test` | `integration_test` |

Setting both a canonical key and its alias to different values is an
`invalid_config` error that names both keys. Saving the config writes only the
canonical keys. `base_ref`, `base_branch`, and `auto_promote_local` are not
aliased: `base_ref` is a resolved-ref candidate separate from `base_branch`,
and promoting is a distinct step after integrating. Existing configs load
unchanged.

A task that is not in progress now reports the error under two codes: the
long-standing `not_in_progress` stays the primary `code`, and
`task_not_in_progress` is added for at least one release. `fleetctl --json`
errors carry both in a `codes` array, and the message names both. Engine RPC
errors raised as fleet errors carry the same `codes` array next to `message`
and `code`, with the primary `code` first; generic `engine_error` and invalid
request payloads are unchanged. The stored task status value `doing` and the board schema are unchanged. To make
the change active, run `./install.sh`, then reload OpenCode. Rolling back means
reinstalling the previous release; no data migration is needed.

## Stuck-work check

Every orchestrator tick (`fleet.md` and `fleet-loop.md`) runs a stuck-work check
right after lease recovery, so a stalled board is acted on instead of reported
as "waiting":

- A workflow run of the current change request head that stays pending, queued, or in
  progress longer than `ci_stall_minutes` (prompt-level default: 20 minutes) is
  treated as hung. Its age comes from the check start time or, failing that,
  the run's queued/created timestamp from the forge; with neither, no stall
  action is taken. The procedure keeps no state: the forge's run attempt number
  is the retry counter, with one shared budget of 2 reruns per change request head: the
  sum over the head's runs of (attempt number - 1) must be below 2 before
  another rerun is requested. Within budget, an active stalled run gets
  `gh run cancel` (safe to repeat each tick while the forge accepts it); a run that completed as cancelled
  gets one `gh run rerun --failed` only if it was active past
  `ci_stall_minutes` before cancellation (createdAt or startedAt compared with
  updatedAt), so an intentional earlier cancel is never undone. A run that has
  not completed is never rerun. Before any rerun, the orchestrator looks up the
  keyed fix task with `fleet_list` (open, closed, or archived) and skips the
  rerun if one exists, so a rejected rerun is never reissued. A definitively rejected rerun (for example
  HTTP 403) is not retried: the orchestrator creates or reuses the keyed fix task
  with the forge error and skips further reruns for that run. The same applies
  to `gh run cancel`: the orchestrator looks up the keyed fix task before any
  cancel and skips it if one exists, and a definitively rejected cancel (for
  example when the credential can read runs but not cancel them) creates or
  reuses that task with the forge error and skips further cancels for that run,
  so a rejected cancel is not retried every tick. Once the budget is
  spent, for a stalled, failed, or threshold-eligible completed-cancelled run,
  the orchestrator stops retrying and creates a fix task with the run link, status, and the
  failed-job log when the run has completed, or an explicit log-unavailable
  reason otherwise. It first runs the same all-status lookup (`fleet_list`; open, closed, or
  archived) and reuses a fix task keyed `PR <number> head <sha> run <run-id>`, so repeated ticks
  never add duplicates. It does not diagnose the logs itself.
- A `doing` task whose owner session has an explicit terminal or not-found
  result from that session's OpenCode host is released with `fleet_handoff` (or
  `fleet_recover` once the lease has expired) instead of waiting for the lease.
  `fleet_status` only identifies the owner session; unknown liveness leaves
  ownership unchanged. A stale `review` task is not handed off: the orchestrator
  redispatches the reviewer and leaves the review state unchanged.
- A review or blocked task with no progress since the previous tick gets a
  concrete action: unblock, re-review, a fix task, or escalation.

`ci_stall_minutes` is read by the orchestrator prompt only; no engine setting
exists for it.

## Global OpenCode configuration

Configure the installed copy in your global `opencode.json(c)` using a path
relative to the OpenCode config directory:

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "plugins": [
    { "package": "./plugins/oc-fleet" }
  ]
}
```

Do not point `plugins` at the repository checkout (for example a `.../plugin`
path inside a clone). Relative plugin paths resolve from the config file that
contains them, so `./plugins/oc-fleet` means
`<opencode-config-dir>/plugins/oc-fleet`.

If an older global config points at the checkout, replace that entry with the
installed relative path above. Keep a reversible backup of the config before
editing it:

```sh
config="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}/opencode.jsonc"
cp -p "$config" "$config.bak"
```

Change only the plugin entry and preserve unrelated settings. If your config
uses `opencode.json` instead of `opencode.jsonc`, back up and edit that file.

## Troubleshooting: "Permission denied: shell" for workers

OpenCode combines permission rules in order (defaults, then global config, then
the agent's own rules) and the last matching rule wins. A shell rule is matched
against the whole command text, so a deny pattern containing wildcards can
match a commit message. An earlier worker rule `git * push *` denied
`git commit -m "fix: push the retry"` even though the command never pushes. The
worker agent now matches only `git -C * push *` and `git --no-pager push*`
besides `git push*`, so commit messages that mention push are allowed. A narrow
later allow rule,
`git -C * commit -m *`, keeps `git -C <dir> commit -m "... push ..."` working
despite the `git -C * push *` deny.

Known limits: shell rules are anchored text patterns, so `git -c key=value push`
and `git --git-dir=<dir> push` are not matched by any deny rule, so the worker's
general shell allow applies instead of a hard deny. A `git -C <dir> push ... commit -m ...`
command would also match the narrow allow. Fleet does not provision push
credentials for workers, but these text rules are not a security boundary;
`git push*` and `gh *` stay denied.

Because the worker agent's rules come after the global ones, a global
`shell` `ask` does not block workers as long as the installed
`agents/fleet-worker.md` allows shell. `fleetctl doctor` reports a
`worker shell` check that evaluates the global `opencode.jsonc` and the
installed worker agent against `git add -A`, a commit whose message mentions
push, a `git -C <dir> commit -m` whose message mentions push, and a compound
add-and-commit. It prints a warning (never a failing
exit code) naming the blocking rule, and an unknown result when a config file
cannot be parsed. A missing global config is fine. The check never edits your
global configuration; reinstall to refresh an outdated worker agent.

## Capturing pasted or attached files

OpenCode Desktop and CLI keep pasted images and attached files in the session's
user-message attachment data (inline base64 content or an embedded-data URI
source), not as standalone files in the project, temporary directories, or
application support folders. A reference such as `@pasted-image-1.png` in a
message is therefore a mention of attachment data carried by the message, not
a path you can find on disk.

The `fleet_capture_attachment` tool copies one such attachment into a board
task through the existing attachment command:

- `id` (required): the board task that receives the file.
- `reference` (optional): a filename or mention text, with or without a
  leading `@` (for example `pasted-image-1.png`, `@pasted-image-1.png`,
  `[Image 1]`, or `clipboard`). When omitted, the most recent attachment in the
  current session's user messages is used.

The capture reads only embedded bytes from user messages in the current
session. It accepts inline sources and URI sources that carry embedded data;
it never opens filesystem paths or follows a source URI. Path-only sources and
other non-approved source types are rejected. The bytes, filename, and media
type are then submitted through the same board attachment command as
`fleet_attach_file`, so they are stored locally in the task attachment store
and returned with the attachment metadata. Use `fleet_attachments` to list the
task's attachments and `fleet_open_attachment` to retrieve the stored metadata
with base64 bytes.

A missing, expired, path-only, unreadable, or rejected attachment returns a
structured error instead of throwing or blocking the rest of the work:

```json
{
  "ok": false,
  "error": {
    "code": "attachment_unavailable",
    "message": "attachment has no embedded bytes in the session; it may have expired or been stored only as a path. Paste or attach the file again."
  }
}
```

Typical codes are `attachment_not_found`, `attachment_unavailable`,
`attachment_source_not_approved`, `attachment_invalid`,
`attachment_source_failed`, and `attachment_command_failed`. If a source has
expired or is stored only as a path, ask the user to paste or attach the file
again in the current session, then retry the capture.

To make a pasted file available after a task is created:

1. In the session where the user pasted or attached the file (for example, the
   orchestrator's session), call `fleet_capture_attachment` with the task id and
   the mention or filename if needed.
2. Any worker, scout, or other session working on that task can then call
   `fleet_attachments` for metadata and `fleet_open_attachment` for the stored
   bytes. A worker or scout whose own session contains the paste can instead
   call `fleet_capture_attachment` directly with the task id.

Do not read arbitrary filesystem paths or copy files from the host to recover
an attachment; the capture tool is limited to approved session-message
attachment data. See [`ATTACHMENTS.md`](ATTACHMENTS.md) for the attachment
storage layout, media type and size limits, and the other attachment tools.
After upgrading to a release that includes this tool, run `./install.sh` and
reload OpenCode as described in [Reload and verify](#reload-and-verify) so the
shared installed plugin exposes capture in every workspace.

## Reload and verify

After installing a new local release:

From the checkout used for the install, run the read-only verifier:

```sh
./install.sh --verify
```

It compares the installed plugin and engine against the checkout and reports a
stale or incomplete installation before you reload OpenCode. If `artifacts/engine`
is absent, it reports that engine comparison was skipped. If it fails, run
`./install.sh` again and re-check.

Then activate the installed release:

1. Run `/reload` in OpenCode to reload plugins, commands, and agents.
2. In OpenCode Desktop 2.6.1, reload or restart the app so it reads the
   installed Psychoscript GUI manifest again:
   - `OpenCode` > `Reload Webview` or `View` > `Reload` reloads the window UI.
   - `OpenCode` > `Restart` (or quit and reopen the app) starts a fresh desktop
     app process.
   - If the background service keeps previous plugin modules or a cached package
     resolution, restart it with `opencode service restart` or quit and reopen
     OpenCode Desktop. A fresh service process is required when the service
     previously loaded a different `./gui-experimental` export for the same
     package name.
3. Confirm the installed package is present and complete:

   ```sh
   config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
   ls "$config_dir/plugins/oc-fleet/package.json" \
     "$config_dir/plugins/oc-fleet/gui/plugin.toml" \
     "$config_dir/plugins/oc-fleet/gui/init.js" \
     "$config_dir/plugins/oc-fleet/boundary-manifest.json" \
     "$config_dir/plugins/oc-fleet/src/server.ts" \
     "$HOME/.local/share/oc-fleet/engine/oc-fleet-engine.dll"
   ```

   The `gui/` directory contains the zero-build Psychoscript modules:
   `init.js`, `host.js`, `bridge.js`, `shell.js`, `board-model.js`,
   `board-controller.js`, `settings.generated.js`, and `view.js`.
   `settings.generated.js` is the checked-in self-contained CommonJS copy of the
   shared TypeScript Settings workflow; `npm run build:gui` verifies its byte
   parity with `src/psychoscript-settings.ts` without rewriting it before
   building the JSX compatibility bundle. The `plugin.toml` manifest declares
   Psychoscript contract `1.21`, entry `init.js`, and the `server-write`
   capability.
4. Confirm the installed package's `./gui-experimental` export resolves to its
   own `gui/plugin.toml`:

   ```sh
   config_dir="${OPENCODE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/opencode}"
   node -e '
     const path = require("node:path")
     const fs = require("node:fs")
     const { createRequire } = require("node:module")
     const root = process.argv[1]
     const resolved = createRequire(path.join(root, "package.json")).resolve("oc-fleet/gui-experimental")
     const expected = path.join(root, "gui", "plugin.toml")
     console.log(resolved)
     if (fs.realpathSync(resolved) !== fs.realpathSync(expected)) process.exit(1)
   ' "$config_dir/plugins/oc-fleet"
   ```

5. Confirm the config still parses and its `plugins` entry is
   `./plugins/oc-fleet`.
6. In the server log (`$HOME/.local/share/opencode/log/opencode.log`), the
   oc-fleet entrypoint should resolve inside the installed plugin directory, not
   inside the repository checkout, and the Psychoscript GUI should load from the
   installed `gui/plugin.toml`. If the log shows an old package resolution,
   restart the service or app as described above.

The script itself only creates/updates files and prints the config shape; the
manual `/reload` or app/service restart activates the installed release.
`./install.sh --verify` only reads files and reports whether the active
installation matches the checkout.

## Updating a running installation

To make a plugin or engine fix active in the running fleet:

A shared-code fix becomes active fleet-wide only through a new local release:
rebuild and reinstall it, verify it, and reload or restart OpenCode. While a
process is running it keeps the code it loaded, so editing an installed file
or reloading only the desktop window does not take effect. Restarting the
service or app loads the installed files; installing a rebuilt release is the
supported path to activate a fix across the fleet.

1. Run the installer from a clean checkout of the revision that contains the
   fix:

   ```sh
   ./install.sh
   ./install.sh --verify
   ```

   Do not edit the running installation by hand or point OpenCode at the
   checkout. If `--verify` reports that the installed plugin or engine does not
   match the checkout, run `./install.sh` again before reloading; this catches
   stale local releases that predate the fix.

2. Run `/reload` in OpenCode. If the background service keeps the previous
   plugin module, an old package resolution, or an engine child from the old
   build, restart it with `opencode service restart` or restart OpenCode Desktop
   (`OpenCode` > `Restart`, or quit and reopen the app).
   `OpenCode` > `Reload Webview` and `View` > `Reload` refresh the desktop
   window UI, but they do not replace a cached server-side plugin module.
   Replacing the installed engine files alone does not update a server process
   that has not reloaded.

3. Confirm the installed engine matches the build output from the checkout:

   ```sh
   cmp "$HOME/.local/share/oc-fleet/engine/OcFleet.Core.dll" \
     artifacts/engine/OcFleet.Core.dll
   cmp "$HOME/.local/share/oc-fleet/engine/oc-fleet-engine.dll" \
     artifacts/engine/oc-fleet-engine.dll
   ls -l "$HOME/.local/share/oc-fleet/engine/oc-fleet-engine.dll"
   ```

4. When a fix affects remote delivery, verify it in a generic workspace with a
   local bare remote: create a reviewed branch, push an earlier head to the
   remote, rewrite the local branch so the reviewed head does not descend from
   that remote head, then call `fleet_deliver`. The delivery must force-push
   with a lease and complete without a manual `git push`.

## Backup, upgrade, and restore

Backup and restore are shared plugin/engine operations, not per-project config,
so a generic workspace with no project-specific configuration gets the same
`fleet_export` and `fleet_import` tools after an upgrade. The development CLI
(in a checkout, `dotnet run --project src/OcFleet.Cli -c Release -- <command>`)
exposes the same commands and options:

```sh
fleetctl export backup.zip --root .
fleetctl import backup.zip --verify-only
fleetctl import backup.zip --root ./restored-project --replace
```

Before an upgrade, take a one-command backup of each project and verify it with
`fleetctl import backup.zip --verify-only` (or `fleet_import` with
`verify_only: true`). The archive contains the board snapshot, durable rules,
reviews, archives, deliveries, postmortems, sync state, and attachments; it
excludes worktrees, logs, caches, locks, loop/pause runtime state, and restore
scratch. `config.json` is optional with `include_config` / `--include-config`
and warns that it may contain local model identifiers and machine paths. See
[`README.md`](../README.md#backup-and-restore) for the format, limits, and
stable errors.

Upgrade order:

1. Run `./install.sh` from the repository root to publish and install the local
   release (never point OpenCode at the checkout).
2. Run `/reload`; if the service keeps the previous modules or package
   resolution, run `opencode service restart` or restart OpenCode Desktop
   (`OpenCode` > `Restart`, or quit and reopen the app).
3. Confirm the installed release files and config entry as in
   [Reload and verify](#reload-and-verify), then open a generic workspace and
   check the board and backup tools are available.

To restore after an upgrade, verify the archive, stop automatic ticks or close
the board session on the target project, and run
`fleetctl import backup.zip --root <project> --replace` (or `fleet_import` with
`replace: true`). Replace validates the archive and staged SQLite board before
writing, uses a per-root lock and journal, and recovers an interrupted replace
on the next attempt. Reopen the project, confirm the board and attachments load,
then reload if needed. Restore only from a verified archive; corrupt or
incompatible archives fail with stable error codes before any target write.

## Psychoscript GUI in OpenCode Desktop 2.6.1

OpenCode Desktop 2.6.1 loads plugin GUIs through Psychoscript contract `1.21`.
The installed package exports `./gui-experimental` as `./gui/plugin.toml`; the
manifest declares `id = "oc-fleet"`, `name = "Fleet"`, `entry = "init.js"`, and
`capabilities = ["server-write"]`. The GUI consists of zero-build CommonJS
modules under `gui/`, so there is no separate GUI bundle to build or point at.

The plugin registers these entry points in Desktop 2.6.1:

- **Fleet** panel tab in the session side region, with a drawer view declared
  for narrow windows.
- **Fleet: Toggle panel** in the command palette (section `session`, keywords
  `fleet board tasks`), also available as the `/fleet` slash command. With a
  routed session it opens the board in the side panel when that surface is
  available, and otherwise opens the **Fleet board** popup. With no routed
  session it toggles the Fleet panel directly.
- **Fleet: Switch board view**, which toggles between the side panel and the
  popup when both views are available.
- **Fleet: Run tick**, **Fleet: Add task**, **Fleet: Pause auto ticks**,
  **Fleet: Resume auto ticks**, and **Fleet: Show context** session commands.
- **Fleet board**, the x-large dialog used for the popup path.

The current supported Desktop 2.6.1 layouts are the Tabs/Sidebar layout and
the popup/narrow-popup layout. The plugin works in both without changing the
Interface layout, editing `drafts.sqlite`, or reopening the session.

- When the routed session has an open tab in the tab strip (`Tabs.List()`
  contains a tab with that `sessionId`) and the window is not narrow
  (`Layout.Narrow()` is false), the board opens in the session side region via
  `Layout.OpenPanel("fleet", ...)`.
- In a narrow window or the popup/narrow-popup layout where the side surface
  is unavailable, the plugin opens the **Fleet board** popup via
  `Dialog.Open("board", ...)` instead. In that state,
  **Fleet: Switch board view** keeps the popup open, and the board's view switch
  is disabled and labeled **Popup only**.
- The popup path is independent of the host side-panel toggle and does not
  require changing the layout, editing `drafts.sqlite`, or reopening the session.
  The host limitation where a side region is keyed by a session tab is described
  upstream in
  [anomalyco/opencode#67681](https://github.com/anomalyco/opencode/issues/67681),
  with the corresponding host change in
  [#67716](https://github.com/anomalyco/opencode/pull/67716); the plugin's
  command-palette and popup path covers it in Desktop 2.6.1 without depending on
  a layout change.

## Rollback

- Restore the backed-up OpenCode config if the plugin entry needs to revert.
- Install a previous release by checking out the matching revision and running
  `./install.sh`, or extract a saved
  `$HOME/.local/share/oc-fleet/releases/oc-fleet-<version>.tar.gz` and place
  its `plugin/` contents at the installed plugin location. Superseded archives
  for a repeated version are kept as
  `oc-fleet-<version>-<timestamp>.tar.gz` beside it.
- To uninstall locally without the script, remove the installed plugin
  directory, the managed `fleet*.md` agent links from the OpenCode config
  `agents/` directory, and the managed `skills/fleet-*/SKILL.md` skill links
  from the OpenCode config `skills/` directory.
- Run `./uninstall.sh` to remove managed `fleet*.md` agent links and
  `skills/fleet-*/SKILL.md` skill links, including links to installed copies,
  while preserving user agents, user skills, custom links, configuration, and
  installed plugin, engine, agent, and skill copies. Remove the oc-fleet plugin
  entry from `opencode.json(c)` separately, then reload OpenCode with `/reload`
  or restart the service.
