# Active-entry playbook

Tests and review can pass while a change lives only in unexported, parallel, or
otherwise unloaded code. This playbook describes the Active-entry declaration
and the gate that ties a runtime change to the shipped entrypoint the host or
user actually loads. It applies to oc-fleet workspaces and to every project the
fleet works on.

## Declaration

A task that changes runtime, user-facing, or externally loaded behavior puts a
declaration in its task body:

```text
Active-entry:
Entry: <repository-relative shipped entrypoint or artifact>
Proof: <exact shell command that exercises that shipped entrypoint>
```

- `Entry:` is the repository-relative path or artifact the host, package export,
  installer, or user loads. It must match the project's configured shipped
  patterns.
- `Proof:` is the exact command the gate runs in the task worktree. It must
  reference the declared `Entry:` and exercise the shipped artifact rather than
  a component test that bypasses it.
- A documentation-only, mechanical, or otherwise non-runtime change records:

```text
Active-entry: not applicable — <one-line reason>
```

The reason is required. The gate rejects `not applicable` when the change
matches a configured runtime pattern.

## Lifecycle workflow

1. **Plan:** the architect names the shipped entrypoint and exact proof command
   in the design decision. The task body carries the `Active-entry` declaration
   before implementation starts.
2. **Implement and test:** the worker tests the shipped entrypoint named in
   `Entry:`. A passing test against an unexported source file or a parallel
   implementation is not verification. The worker runs the proof command in the
   task worktree.
3. **Submit:** submission evidence must contain the exact proof command from the
   task body. The Active-entry board write port validates the declaration and
   shipped entrypoint, runs the exact proof command in the task worktree, and
   records the evidence. A failure rejects the submission before the inner write
   port is called.
4. **Finish and Deliver:** the board write port and delivery port revalidate the
   declaration against the task diff, require recorded proof evidence, and rerun
   the proof against the shipped artifact. A rejection reaches neither the inner
   board write port nor the delivery port. The `force` flag cannot bypass the
   gate.
5. **Disable only deliberately:** set `active_entry.enabled` to `false` in
   fleet configuration when a workspace cannot run proofs; the default is
   enabled.

## Configuration

`active_entry` is part of the fleet configuration, with an example in
`config/fleet.example.json`:

```json
"active_entry": {
  "enabled": true,
  "runtime_patterns": ["^plugin/(?!test/|docs/).+\\.[A-Za-z0-9]+$"],
  "shipped_patterns": ["^plugin/gui/", "^dist/", "^build/"],
  "proof_timeout_seconds": 120
}
```

- `runtime_patterns` are regular expressions matched against changed paths.
  Defaults cover source, package, service, plugin, and library surfaces while
  excluding documentation, tests, config, and declaration-only files. They are
  a starting set, not an exhaustive map of every layout: root-level scripts,
  custom source directories, and other project-specific runtime paths are not
  matched until they are added to `runtime_patterns`, and changes that match no
  runtime pattern are not gated.
- `shipped_patterns` are regular expressions matched against `Entry:` after
  path normalization (`./` and backslash separators are handled). Defaults cover
  package-export runtime entries, built CLI/service output, and release
  binaries.
- `proof_timeout_seconds` must be between 1 and 3600. A timeout or non-zero exit
  is a failing proof.

## Worked example: package-export plugin

A plugin ships its GUI through a package export that loads `plugin/gui/init.js`.
An experimental source tree at `plugin/src/gui.tsx` is not exported by the
package, so a test importing only that source file proves nothing about the
runtime the host loads. The task declares the shipped package-export plugin
entrypoint and runs the proof against it:

```text
Active-entry:
Entry: plugin/gui/init.js
Proof: node --test plugin/test/gui.test.mjs && node plugin/gui/init.js
```

The gate rejects an entry such as `plugin/src/gui.tsx` with
`active_entry_unexported`, and rejects a proof that does not reference
`plugin/gui/init.js` with `active_entry_proof_mismatch`. The proof command must
resolve the package export and exercise the shipped entry rather than a dead
source-only path.

## Worked example: built CLI/service

A compiled CLI or service is verified through its built artifact, not through an
untested source entry:

```text
Active-entry:
Entry: dist/cli.js
Proof: node dist/cli.js --version
```

For a compiled binary or service endpoint, name the built artifact and prove it
directly, for example:

```text
Active-entry:
Entry: src/Service/bin/Release/net11.0/service
Proof: src/Service/bin/Release/net11.0/service --self-check
```

A built CLI/service proof can also hit the shipped HTTP route when that is the
user-facing surface, for example `curl --fail http://127.0.0.1:8080/health`
after starting the built service. The same rule applies: the declared artifact
must be the built entrypoint that ships, and the proof must resolve it.

## Failure codes

| Code | Meaning |
| --- | --- |
| `active_entry_declaration_missing` | A runtime change has no `Active-entry` declaration. |
| `active_entry_not_applicable` | A runtime change tried to use `not applicable`. |
| `active_entry_invalid` | The declaration is malformed or the entry path is unsafe. |
| `active_entry_unexported` | The declared entry does not resolve to a shipped artifact pattern. |
| `active_entry_proof_mismatch` | The proof command does not reference the declared entry. |
| `active_entry_evidence_missing` | Submit or the revalidating command lacks the exact proof command in evidence. |
| `active_entry_proof_failed` | The proof command exited non-zero or timed out. |
| `active_entry_diff_unavailable` | The task diff could not be read; fetch or update the branch with the base branch and retry. |
| `active_entry_worktree_missing` | The task has runtime changes but no worktree to run the proof in. |
| `invalid_config` | An Active-entry pattern or timeout is invalid. |

## Reviewer and verifier checklist

- The task body has a valid `Active-entry` declaration when it changes runtime,
  user-facing, or externally loaded behavior.
- `Entry:` is the shipped entrypoint the host or user loads; the diff does not
  add a parallel dead or unexported implementation that tests target instead.
- Submission evidence contains the exact proof command; the verifier reruns it
  in the task worktree and observes a zero exit against the shipped artifact.
- A rejection at Submit, Finish, or Deliver reports a stable code above and
  performs no inner board write or delivery call.
- Real UI, interaction, visual, and end-to-end verification still follows the
  isolated-VM rules and the existing CQRS and boundary-testing playbooks.

## Limits

The gate checks changed path patterns, declaration syntax, shipped entry
patterns, proof evidence, and proof execution. It does not replace real UI
verification, contract suites, or review of whether the proof command is
semantically strong enough; reviewers and verifiers judge that. The proof
check is mechanical: the command must reference the declared entry and exit
zero, so a command that names the shipped artifact without exercising the
changed behavior still passes the gate. Proofs run once at Submit and are rerun
at Finish and Deliver to catch an unloaded or dead artifact. A diff read failure
fails closed and names the base-branch update needed to retry.

See [`CQRS.md`](CQRS.md), [`BOUNDARY-PLAYBOOK.md`](BOUNDARY-PLAYBOOK.md), and
[`TESTING.md`](TESTING.md) for the related architecture and test workflows.
