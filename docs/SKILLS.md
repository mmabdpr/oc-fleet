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
The frontmatter is minimal: `name` must match the directory-derived ID, and
`description` must state the trigger. Project rules, the architect decision,
and declared test commands remain authoritative when a skill and a task differ.

Skill IDs keep the `fleet-*` prefix so oc-fleet assets are easy to identify in
the global discovery directory and do not collide with project skills.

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
Restricted roles (architect, verifier, and scout) receive the `skill` permission
only for `fleet-*` resources; worker and reviewer roles gain the same allow
while keeping their `*browser*` and `computer-use*` skill denials. Prompt files
reference the skill IDs instead of copying the skill bodies, so there is one
canonical body per direction.

## Precedence

OpenCode skill precedence is project `.opencode/skills` first, then global
config skills such as `$config_dir/skills`, then `.agents/` and `.claude/`, then
built-in skills. A project skill with the same ID can therefore override a
global `fleet-*` skill; keep project overrides deliberate, and rely on the
`fleet-*` IDs to avoid accidental shadowing of unrelated user skills.

## Rollback and uninstall

Rollback by reinstalling the previous release with `./install.sh` from that
revision, or run `./uninstall.sh` to remove only managed `fleet-*` skill links
and leave user skills, custom links, configuration, and installed skill data
untouched. Remove the oc-fleet plugin entry from `opencode.json(c)` separately
when uninstalling the plugin completely. Reload OpenCode with `/reload` or
restart the service after a rollback or uninstall.

## Follow-up work

UI design principles guidance links `fleet-ui-design` without copying its body.
A later change migrates remaining playbook prose to these canonical skills.
