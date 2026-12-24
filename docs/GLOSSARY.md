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

## How agents use it

The coordinator loads the applicable terms for a task and includes them under a
`GLOSSARY:` heading in the architect, worker, reviewer, and verifier briefs.
Workers use the canonical terms in code, tests, commit messages, and docs.
Reviewers report a banned alias or an undefined domain term as an S2 finding.
