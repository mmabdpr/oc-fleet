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
Proof: <configured proof identifier or exact approved shell command>
```

- `Entry:` is the repository-relative path or artifact the host, package export,
  installer, or user loads. It must match the project's configured shipped
  patterns. When a configured package manifest covers the entry, the entry must
  also be reachable through the manifest's exports (including an export that
  targets a plugin manifest whose own entry names the shipped file).
- `Proof:` is a proposal from the task body, not trusted shell text. Only a
  proof identifier listed in `active_entry.approved_proofs` or the exact command
  of an approved proof in `active_entry.proofs` is executed in the task
  worktree. The resolved command must reference the declared `Entry:` and
  exercise the shipped artifact rather than a component test that bypasses it.
  An unapproved proposal fails closed with `active_entry_proof_unapproved`
  without running a shell.
- A documentation-only, mechanical, or otherwise non-runtime change records:

```text
Active-entry: not applicable — <one-line reason>
```

The reason is required. The gate rejects `not applicable` when the change
matches a configured runtime pattern.

## Lifecycle workflow

1. **Plan:** the architect names the shipped entrypoint and exact proof command
   in the design decision. The task body carries the `Active-entry` declaration
   before implementation starts, and the workspace configuration locally
   approves the proof identifier or exact command.
2. **Implement and test:** the worker tests the shipped entrypoint named in
   `Entry:`. A passing test against an unexported source file or a parallel
   implementation is not verification. The worker runs the proof command in the
   task worktree and records it in submission evidence.
3. **Submit:** the Active-entry board write port performs a read-only lifecycle
   preflight before executing anything: the task must be in progress, its
   worktree must exist and be clean on the task branch, and the actual worktree
   HEAD is pinned. The gate diffs that same pinned commit, validates the
   declaration and shipped entry/export through configured package manifests,
   resolves the locally approved proof, requires the resolved proof command in
   submission evidence, runs it in the task worktree, and verifies the resolved
   artifact exists afterward. The board write receives the same pinned head, so
   the recorded submission cannot silently diff a different commit. A failure
   rejects the submission before the inner write port is called.
4. **Finish and Deliver:** the board write port and delivery port revalidate the
   declaration against the task diff at the recorded head, read submitted proof
   evidence directly from the task event store (so later review or delivery
   events cannot hide it), and rerun the approved proof against the shipped
   artifact. A detached or switched worktree or a rejected proof reaches neither
   the inner board write port nor the delivery port. The `force` flag cannot
   bypass the gate.
5. **Disable only deliberately:** set `active_entry.enabled` to `false` in
   fleet configuration when a workspace cannot run proofs; the default is
   enabled.

## Configuration

`active_entry` is part of the fleet configuration, with an example in
`config/fleet.example.json`:

```json
"active_entry": {
  "enabled": true,
  "runtime_patterns": [
    "^(?!(?:.*/)?(?:vitest|jest|playwright)\\.(?:config|workspace)\\.(?:[cm]?[jt]s|json)$)plugin/(?!test/|docs/).+\\.[A-Za-z0-9]+$",
    "^plugin/(package\\.json|tsconfig\\.json)$",
    "^(?!(?:.*/)?(?:vitest|jest|playwright)\\.(?:config|workspace)\\.(?:[cm]?[jt]s|json)$)(src|apps)/(?!.*(?:^|/)(?:test|tests)/).+\\.[A-Za-z0-9]+$",
    "^(?!(?:.*/)?(?:vitest|jest|playwright)\\.(?:config|workspace)\\.(?:[cm]?[jt]s|json)$)(packages|functions|cmd|internal|pkg|lib)/",
    "^main\\.go$",
    "^(Cargo\\.toml|build\\.rs)$",
    "^package\\.json$"
  ],
  "shipped_patterns": ["^plugin/gui/", "^dist/", "^build/"],
  "proof_timeout_seconds": 120,
  "proofs": {
    "engine-active-entry-proof": "dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter FullyQualifiedName~ActiveEntryEngineProofTests && test -x src/OcFleet.Engine/bin/Release/net11.0/oc-fleet-engine"
  },
  "approved_proofs": ["engine-active-entry-proof"],
  "package_manifests": ["plugin/package.json"]
}
```

- `runtime_patterns` are regular expressions matched against changed paths.
  Defaults cover source, package, service, plugin, and library surfaces. They
  exclude documentation and test directories under those surfaces, and test
  runner configurations: files named `vitest`, `jest`, or `playwright` followed
  by `.config` or `.workspace` and a JavaScript, TypeScript, or JSON extension.
  Other configuration, such as `vite.config.ts`, `tsconfig.json`, or
  `package.json`, still counts as runtime. A configured list replaces the
  defaults, so a custom list needs its own exclusion. The defaults are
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
- `proofs` maps proof identifiers to shell commands. `approved_proofs` lists the
  identifiers the workspace locally approves to execute. It must reference
  defined, unique identifiers; an unknown or duplicate identifier fails closed
  with `invalid_config`. A task body can propose an approved identifier or its
  exact command, and evidence must record the resolved command that ran.
- `package_manifests` lists repository-relative package or plugin manifests used
  to resolve exported entries. Each manifest's `exports` targets are checked,
  and manifest files targeted by an export are followed to their own `entry` or
  exports so a package export to a plugin manifest resolves to the loaded
  runtime file. An entry covered by a configured manifest that is not exported
  fails with `active_entry_unexported`.
- The resolved artifact or exported file must exist in the task worktree after
  the proof command finishes; an absent or unbuilt artifact fails with
  `active_entry_artifact_missing`. This lets a build proof create the artifact
  while still rejecting a declaration that names dead or unloaded code.

## Worked example: package-export plugin

A plugin ships its GUI through a package export: `plugin/package.json` exports
`./gui-experimental` as `./gui/plugin.toml`, and that plugin manifest names
`entry = "init.js"`, resolving to `plugin/gui/init.js`. An experimental source
tree at `plugin/src/gui.tsx` is not exported by the package, so a test importing
only that source file proves nothing about the runtime the host loads. The
package is declared in `package_manifests`, and the proof uses the existing
package contract harness rather than launching the browser plugin module
directly:

```json
"active_entry": {
  "package_manifests": ["plugin/package.json"],
  "proofs": {
    "package-plugin-contract": "node --experimental-strip-types --test plugin/test/board-ui-contract.test.ts plugin/test/psychoscript-package.test.ts && node --check plugin/gui/init.js"
  },
  "approved_proofs": ["package-plugin-contract"]
}
```

```text
Active-entry:
Entry: plugin/gui/init.js
Proof: package-plugin-contract
```

The configured manifest exports `./gui-experimental` to `plugin/gui/plugin.toml`
and that manifest's `entry` resolves to `plugin/gui/init.js`, so the entry
passes export resolution. The proof runs the existing package contract suite and
syntax-checks the shipped GUI entrypoint in the task worktree. The gate rejects
an entry such as `plugin/src/gui.tsx` with `active_entry_unexported`, rejects an
unconfigured or unapproved proof with `active_entry_proof_unapproved`, and
rejects a proof that resolves to a command without the declared entry with
`active_entry_proof_mismatch`. If the proof succeeds but the resolved file is
absent, the gate rejects it with `active_entry_artifact_missing`.

## Worked example: built CLI/service

A compiled CLI or service is verified through its built artifact, not through an
untested source entry. Configure and approve the exact command under
`proofs`/`approved_proofs` like the package example:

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

The build or proof step must produce the declared artifact before the gate's
post-proof existence check. A built CLI/service proof can also hit the shipped
HTTP route when that is the user-facing surface, for example
`curl --fail http://127.0.0.1:8080/health` after starting the built service. The
same rule applies: the declared artifact must be the built entrypoint that
ships, the resolved proof must be locally approved, and the proof must resolve
it.

## Failure codes

| Code | Meaning |
| --- | --- |
| `active_entry_declaration_missing` | A runtime change has no `Active-entry` declaration. |
| `active_entry_not_applicable` | A runtime change tried to use `not applicable`. |
| `active_entry_invalid` | The declaration is malformed or the entry path is unsafe. |
| `active_entry_unexported` | The declared entry does not resolve to a shipped artifact pattern or configured manifest export. |
| `active_entry_proof_mismatch` | The resolved proof command does not reference the declared entry. |
| `active_entry_proof_unapproved` | The task-body proof proposal is not configured and locally approved in the workspace. |
| `active_entry_artifact_missing` | The resolved artifact or export does not exist after the proof runs. |
| `active_entry_worktree_mismatch` | The task worktree is detached, switched to another branch, or at a mismatched commit. |
| `active_entry_evidence_missing` | Submit or the revalidating command lacks the exact resolved proof command in evidence. |
| `active_entry_proof_failed` | The proof command exited non-zero or timed out. |
| `active_entry_diff_unavailable` | The task diff could not be read; fetch or update the branch with the base branch and retry. |
| `active_entry_worktree_missing` | The task has runtime changes but no worktree to run the proof in. |
| `invalid_config` | An Active-entry pattern, timeout, proof definition, approval, or manifest path is invalid. |

## Reviewer and verifier checklist

- The task body has a valid `Active-entry` declaration when it changes runtime,
  user-facing, or externally loaded behavior.
- `Entry:` is the shipped entrypoint the host or user loads and resolves through
  configured manifest exports; the diff does not add a parallel dead or
  unexported implementation that tests target instead.
- The proof identifier or exact command is locally approved in workspace
  configuration, and submission evidence contains the resolved command.
- The resolved artifact exists in the task worktree after the proof; the
  verifier reruns it there and observes a zero exit against the shipped artifact.
- A rejection at Submit, Finish, or Deliver reports a stable code above and
  performs no inner board write or delivery call; `force` does not bypass it.
- Real UI, interaction, visual, and end-to-end verification still follows the
  isolated-VM rules and the existing CQRS and boundary-testing playbooks.

## Limits

The gate checks changed path patterns, declaration syntax, shipped entry
patterns, configured package exports, locally approved proof execution, resolved
artifact existence, pinned worktree commits, event-store proof evidence, and
proof exit status. It does not replace real UI verification, contract suites, or
review of whether the proof command is semantically strong enough; reviewers
and verifiers judge that. The proof check is mechanical: the resolved command
must reference the declared entry, be locally approved, and exit zero, and the
resolved artifact must exist afterward, so a command that names the shipped
artifact without exercising the changed behavior can still pass the gate. Proofs
run once at Submit and are rerun at Finish and Deliver to catch an unloaded or
dead artifact. A diff read failure fails closed and names the base-branch update
needed to retry.

See [`CQRS.md`](CQRS.md), [`BOUNDARY-PLAYBOOK.md`](BOUNDARY-PLAYBOOK.md), and
[`TESTING.md`](TESTING.md) for the related architecture and test workflows.
