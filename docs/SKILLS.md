# Fleet skills

Audience: users and contributors who install, update, verify, or roll back the
fleet OpenCode skills.

Fleet skills are repository-tracked, Markdown-only OpenCode capabilities that
deliver standing engineering directions without bloating every agent prompt.
OpenCode discovers each skill from its `SKILL.md` file, advertises its name and
description, and loads the body through the host `skill` tool when a role
matches its trigger.

## Catalog

| Skill ID | Repository path | Load when |
| --- | --- | --- |
| `fleet-testing` | `skills/fleet-testing/SKILL.md` | A task changes tests or behavior, declares `Boundary:`, or needs red evidence and boundary-test verification. |
| `fleet-cqrs` | `skills/fleet-cqrs/SKILL.md` | A task declares `CQRS:` or changes a read path, write path, or persistence. |
| `fleet-ui-design` | `skills/fleet-ui-design/SKILL.md` | A task is tagged `visual` or touches UI surfaces, layout, interaction, or accessibility. |

Each skill lives in its own directory with only a `SKILL.md` file. The body is
canonical pure Markdown with no executable scripts, no Python, and no secrets.
The frontmatter is minimal: `name` is the display label OpenCode advertises,
and matching it to the directory-derived ID is a fleet asset convention
enforced by repository contract tests; `description` must state the trigger.
Project rules, the architect decision, and declared test commands remain
authoritative when a skill and a task differ.

Skill IDs keep the `fleet-*` prefix so oc-fleet assets are easy to identify in
the global discovery directory and reduce accidental collisions with unrelated
project skills. A project skill with the same ID still overrides the global
`fleet-*` skill; see Precedence below.

## Install, update, and verify

`./install.sh` packages `skills/` into the release archive, installs the
contents at `$HOME/.local/share/oc-fleet/skills`, and links each installed skill
into global OpenCode discovery as `$config_dir/skills/fleet-*/SKILL.md`, where
`$config_dir` is `${XDG_CONFIG_HOME:-$HOME/.config}/opencode` or
`$OPENCODE_CONFIG_DIR` when set. The installer preserves user skills and
`opencode.json(c)`, refuses a non-symlink collision at a managed link path,
and prunes only stale links that point into the managed skills directory.
Updating is the same `./install.sh` run.

`./install.sh --verify` is read-only. It compares the installed skill payload
with this checkout and confirms each managed skill link still resolves to the
installed `SKILL.md`; stale skill data or a missing or repointed link fails with
a reinstall hint. To activate an install or update, run `./install.sh`, then
`./install.sh --verify`, then reload OpenCode with `/reload` or restart the
OpenCode service.

## Permissions

Every fleet agent prompt names the three skill IDs and their triggers. The
`fleet.md` and `fleet-loop.md` orchestrators include the same trigger block.
All seven fleet prompts add the `skill` permission for `fleet-*` resources:
worker and reviewer retain `skill *` access with `*browser*` and
`computer-use*` denies, while architect, verifier, and scout allow only
`fleet-*` skills. Prompt files reference the skill IDs instead of copying the
skill bodies, so there is one canonical body per direction.

## Precedence

OpenCode registers skill sources from lowest to highest precedence: built-in
skills, `.claude/skills`, `.agents/skills`, global config skills
(`$config_dir/skills`), project `.opencode/skills`, and explicit `skills`
entries in `opencode.json(c)`; a later source wins. Global compatibility skills
register before ancestor-to-project compatibility skills, and explicit config
entries rank above project skills. A project skill or explicit config entry with
the same ID can therefore override a global `fleet-*` skill; keep overrides
deliberate, and rely on the `fleet-*` IDs to avoid accidental shadowing of
unrelated user skills.

## Rollback and uninstall

Rollback by reinstalling the previous release with `./install.sh` from that
revision, or run `./uninstall.sh` to remove managed `fleet*.md` agent links and
`skills/fleet-*/SKILL.md` skill links while leaving user agents, user skills,
custom links, configuration, and installed agent and skill data untouched.
Remove the oc-fleet plugin entry from `opencode.json(c)` separately when
uninstalling the plugin completely. Reload OpenCode with `/reload` or restart
the service after a rollback or uninstall.

## Versioning and tests

The skills version with the release and the checkout: `./install.sh` packages
the current `skills/` tree into the release archive and the installed payload,
so a release and its skills move together. `./install.sh --verify` compares
the installed skill payload with the checkout and checks that every managed
`skills/fleet-*/SKILL.md` link resolves to the installed file.

Contract, role, installer, and package tests guard the skill assets: contract
tests cover the catalog, frontmatter triggers, canonical bodies,
documentation, and prompt-to-skill references; role tests cover triggers,
permissions, and permission ordering; installer tests cover payload
installation, managed links, verification, collision preflight, and uninstall;
package tests cover the release archive and installed package shipping the
skills. Update skill bodies and their contract expectations in the same change.
