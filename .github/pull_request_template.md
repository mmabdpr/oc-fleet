<!--
Keep pull request bodies to Summary, Changes, Verification, and Risk.
Use a Conventional Commits title that describes the product change, for example: ci: add plugin checks
Ordinary product words such as board, fleet, worktree, and kanban are allowed when they describe the change; never replace descriptive words with placeholders such as `[redacted]`.
Do not include task IDs, `fleet/` branch names, `.fleet` or worktree paths, internal process metadata, private paths, or secrets.
Keep commit messages self-contained: describe the product change; never defer the description to the pull request.
-->

## Summary

<!-- What problem does this change solve, and why now? -->

## Changes

<!-- Bullet the concrete changes. Mention behavior and user-visible effects. -->

## Verification

<!-- Exact commands and results. Include CI workflow names when relevant. -->

### Test classification

<!-- Tick every kind that applies. See docs/TESTING.md for the four kinds. -->

- [ ] State-based unit/microtest
- [ ] Collaboration (client behavior against test doubles)
- [ ] Contract (semantic supplier behavior clients rely on)
- [ ] True external-boundary integration (thin, at a third-party or system boundary)
- [ ] No new or changed tests

Boundary rationale: <!-- Which boundaries are real, which collaborators are stubbed, and which contract tests back each stub or expectation? -->

Architecture impact: <!-- Does this change cross a layer, add a dependency, or touch a guard? State the dependency direction and the boundary that protects it. Write "none" when the change is local. -->

- [ ] `dotnet test ... --filter "FullyQualifiedName~OcFleet.Tests.ArchitectureTests"`
- [ ] `cd plugin && npm run lint:boundaries`

- [ ] `dotnet format OcFleet.slnx --verify-no-changes`
- [ ] `dotnet format apps/board-prototype/BoardPrototype.slnx --verify-no-changes`
- [ ] `dotnet build OcFleet.slnx -c Release --no-restore`
- [ ] `dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore`
- [ ] `dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --collect:"XPlat Code Coverage" --settings tests/OcFleet.Tests/coverlet.runsettings --results-directory artifacts/coverage && dotnet test tests/OcFleet.VmRunner.Tests/OcFleet.VmRunner.Tests.csproj -c Release --no-build --collect:"XPlat Code Coverage" --settings tests/OcFleet.VmRunner.Tests/coverlet.runsettings --results-directory artifacts/coverage && dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj -c Release --no-build --collect:"XPlat Code Coverage" --settings apps/board-prototype/coverlet.runsettings --results-directory artifacts/coverage && bash scripts/oc-fleet-vm.sh coverage artifacts/coverage`
- [ ] `cd plugin && npm run lint && npm run format:check && npm run typecheck && npm test`

## Risk

<!-- Failure modes, rollout or rollback notes, and anything reviewers should scrutinize. -->

<!--
Risk-based declarations. Fill in only the ones that apply; omit both for docs-only or otherwise local changes
(or write "not applicable").
-->

CQRS: <!-- Applies when handlers, read/write ports, or persistence change. Name the read path and the write path and how they stay separate (queries never mutate; commands write only through their write port). See https://github.com/mmabdpr/oc-fleet/blob/dev/docs/CQRS.md -->

Boundary: <!-- Applies when an external boundary or layer dependency changes. Name the owner, the dependency direction, and how it is verified (owned port, adapter, contract or guardrail test). See https://github.com/mmabdpr/oc-fleet/blob/dev/docs/BOUNDARY-PLAYBOOK.md -->

Active-entry: <!-- Applies when the change touches runtime, user-facing, or externally loaded behavior. Quote the task body declaration with the shipped Entry and exact Proof command, or "not applicable — <reason>" for docs-only or non-runtime changes. See https://github.com/mmabdpr/oc-fleet/blob/dev/docs/ACTIVE-ENTRY-PLAYBOOK.md -->
